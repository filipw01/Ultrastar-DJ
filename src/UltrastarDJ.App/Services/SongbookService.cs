using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using UltrastarDJ.Core.Abstractions;
using UltrastarDJ.Core.Game;
using UltrastarDJ.Core.Playback;
using UltrastarDJ.Core.Queue;
using UltrastarDJ.Core.Songbook;
using UltrastarDJ.Core.Songs;
using UltrastarDJ.Infrastructure;
using UltrastarDJ.Infrastructure.Songbook;
using UltrastarDJ.App.Localization;

namespace UltrastarDJ.App.Services;

/// <summary>
/// A guest's wish, shown in the queue widget until the DJ queues or dismisses it. <paramref name="FromBefore"/>: kept
/// over a restart — no longer connected to the guest's phone. Greyed while its song cannot be played (drive unplugged,
/// USDB offline).
/// </summary>
public sealed record SongRequest(string Id, Song Song, string Guest, DateTime At, bool FromBefore = false, bool IsAvailable = true, string? UnavailableTip = null)
{
    public double Opacity => IsAvailable ? 1.0 : 0.4;
    public string? GuestTip => FromBefore ? L.T("queue.requested_before_restart") : null;
}

/// <summary>
/// Guest songbook: hosts <see cref="SongbookServer"/>, feeds it library/queue state and collects requests.
/// Settings (port, PIN, autostart) are persisted.
/// </summary>
public sealed class SongbookService : ISongbookBackend, IAsyncDisposable
{
    private const string SettingsName = "songbook";

    private readonly LibraryService _library;
    private readonly UsdbService _usdb;
    private readonly SidecarLocator _sidecars;
    private readonly PlaybackService _playback;
    private readonly OutputsService _outputs;
    private readonly PlayersService _players;
    private readonly Playlist _playlist;
    private readonly NotificationService _notifications;
    private readonly ISettingsStore _settings;
    private readonly ILogger<SongbookService> _log;
    private readonly SongbookServer _server;
    private SongbookDocument _doc;

    public SongbookService(LibraryService library, PlaybackService playback, OutputsService outputs, PlayersService players, Playlist playlist, NotificationService notifications,
        ISettingsStore settings, UsdbService usdb, SidecarLocator sidecars, ILoggerFactory loggers, SongMarksService marks, LoadFailureService failures)
    {
        _marks = marks;
        _failures = failures;
        marks.Changed += UpdateNotOffered;
        failures.Changed += () => Dispatcher.UIThread.Post(UpdateNotOffered);
        UpdateNotOffered();
        _sidecars = sidecars;
        _library = library;
        _usdb = usdb;
        library.Changed += OnLibraryChanged;
        library.AvailabilityChanged += OnLibraryChanged;
        _playback = playback;
        _outputs = outputs;
        _players = players;
        _playlist = playlist;
        // Remember which accepted requests went on stage (their status turns "sung" once another song is loaded —
        // from the queue or the library), and refresh who is shown as requester in the queue and the Game Player.
        playlist.Changed += OnStageChanged;
        playback.StateChanged += _ => OnStageChanged();
        _notifications = notifications;
        _settings = settings;
        _log = loggers.CreateLogger<SongbookService>();
        _doc = settings.Load(SettingsName, SongbookDocument.Default());
        _server = new SongbookServer(this, loggers.CreateLogger<SongbookServer>()) { Pin = PinEnabled ? _doc.Pin : null };
        RestoreParty();
        playlist.Changed += SaveParty;
        // A drive plugged in or USDB back online: the waiting requests' greying follows.
        library.AvailabilityChanged += () => Dispatcher.UIThread.Post(RefreshRequests);
    }

    /// <summary>Raised on the UI thread.</summary>
    public event Action? Changed;

    public bool IsRunning => _server.IsRunning;
    public int Port => _doc.Port;
    /// <summary>The DJ's choice, also with the public link (the panel warns when it is off there); never changed by a start.</summary>
    public bool PinEnabled => _doc.PinEnabled;
    public string Pin => _doc.Pin;
    public bool AutoStart => _doc.AutoStart;
    /// <summary>Guests may request songs; off = the songbook is only for browsing (not every DJ wants requests).</summary>
    public bool RequestsOpen => !_doc.RequestsClosed;

    public void SetRequestsOpen(bool open) => Save(_doc with { RequestsClosed = !open });
    public string? LastError { get; private set; }
    public ObservableCollection<SongRequest> Requests { get; } = [];

    /// <summary>http://&lt;lan-ip&gt;:port for every active IPv4 interface — what guests type or scan.</summary>
    public IReadOnlyList<string> Urls()
    {
        List<string> urls = [];
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation ip in nic.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    urls.Add($"http://{ip.Address}:{_doc.Port}");
                }
            }
        }

        return urls;
    }

    /// <summary>
    /// The one address for the beamer's QR code: the Wi-Fi one guests' phones can reach (Core.Songbook.SongbookAddress),
    /// or null when the songbook is off or the Mac has no usable network.
    /// </summary>
    public string? GuestUrl()
    {
        if (!IsRunning)
        {
            return null;
        }

        List<LocalAddress> addresses = [];
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            bool wireless = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            bool ethernet = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet;
            foreach (UnicastIPAddressInformation ip in nic.GetIPProperties().UnicastAddresses)
            {
                if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    addresses.Add(new LocalAddress(ip.Address.ToString(), wireless, ethernet));
                }
            }
        }

        // Public-link mode: only the public address works (none while connecting); Wi-Fi mode: the Wi-Fi address.
        if (_doc.PublicLink)
        {
            return PublicUrl;
        }

        return SongbookAddress.Best(addresses) is { } best ? $"http://{best}:{_doc.Port}" : null;
    }

    public async Task StartAsync()
    {
        LastError = null;
        try
        {
            // One way in at a time: in public-link mode only cloudflared (on this Mac) reaches the server.
            await _server.StartAsync(_doc.Port, localOnly: _doc.PublicLink).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            LastError = L.F("songbook.cannot_listen", _doc.Port, ex.Message);
            _log.LogWarning(ex, "Songbook start failed");
        }

        Notify();
        if (_server.IsRunning && _doc.PublicLink)
        {
            await StartTunnelAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        await StopTunnelAsync().ConfigureAwait(false);
        await _server.StopAsync().ConfigureAwait(false);
        Notify();
    }

    // ── Public link (Cloudflare Quick Tunnel) for guests on mobile data ──
    private const int TunnelRetries = 3;
    private static readonly TimeSpan TunnelRetryDelay = TimeSpan.FromSeconds(5);
    private CloudflareTunnel? _tunnel;
    private int _tunnelRetries;

    public bool PublicLink => _doc.PublicLink;
    /// <summary>The public https address while the tunnel runs; the beamer's QR code shows it instead of the Wi-Fi one.</summary>
    public string? PublicUrl { get; private set; }
    /// <summary>"Connecting…", "Reconnecting…" or why the link failed; empty while it works or is off.</summary>
    public string PublicStatus { get; private set; } = "";

    /// <summary>
    /// Wi-Fi or public link — one at a time. While running, the active one stops and the other starts: the server
    /// restarts on the other binding (all interfaces / this Mac only) and the tunnel follows.
    /// </summary>
    public async Task SetPublicLinkAsync(bool on)
    {
        if (on == _doc.PublicLink)
        {
            return;
        }

        bool wasRunning = IsRunning;
        if (wasRunning)
        {
            await StopAsync().ConfigureAwait(false);
        }

        Save(_doc with { PublicLink = on });
        _server.Pin = PinEnabled ? _doc.Pin : null;
        _tunnelRetries = 0;
        if (wasRunning)
        {
            await StartAsync().ConfigureAwait(false);
        }

        Notify();
    }

    private async Task StartTunnelAsync()
    {
        if (_sidecars.Cloudflared is not { } exe)
        {
            SetPublic(null, L.T("songbook.cloudflared_missing"));
            return;
        }

        SetPublic(null, _tunnelRetries == 0 ? L.T("songbook.connecting") : L.T("songbook.reconnecting"));
        _tunnel ??= new CloudflareTunnel(exe, _log);
        _tunnel.Ended -= OnTunnelEnded;
        _tunnel.Ended += OnTunnelEnded;
        try
        {
            string url = await _tunnel.StartAsync(_doc.Port).ConfigureAwait(false);
            _tunnelRetries = 0;
            SetPublic(url, "");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.LogWarning(ex, "Public link failed");
            SetPublic(null, ex.Message);
        }
    }

    // cloudflared died (network gone, Cloudflare hiccup): a few retries, then the reason in the panel. The beamer's QR
    // code is hidden meanwhile (the Wi-Fi address is closed in this mode).
    private void OnTunnelEnded()
    {
        if (!_doc.PublicLink || !IsRunning)
        {
            return;
        }

        if (_tunnelRetries++ >= TunnelRetries)
        {
            SetPublic(null, L.T("songbook.link_lost"));
            _notifications.Warn(L.T("songbook.link_lost_toast"), L.T("songbook.link_lost_toast_detail"));
            return;
        }

        SetPublic(null, L.T("songbook.reconnecting"));
        _ = Task.Delay(TunnelRetryDelay).ContinueWith(_ => StartTunnelAsync(), TaskScheduler.Default).Unwrap();
    }

    private async Task StopTunnelAsync()
    {
        if (_tunnel is { } t)
        {
            t.Ended -= OnTunnelEnded;
            await t.StopAsync().ConfigureAwait(false);
        }

        SetPublic(null, "");
    }

    private void SetPublic(string? url, string status)
    {
        PublicUrl = url;
        PublicStatus = status;
        Notify();
    }

    public Task AutoStartAsync() => _doc.AutoStart ? StartAsync() : Task.CompletedTask;

    public void SetAutoStart(bool on) => Save(_doc with { AutoStart = on });

    public void SetPinEnabled(bool on)
    {
        Save(_doc with { PinEnabled = on });
        _server.Pin = PinEnabled ? _doc.Pin : null;
    }

    public void RegeneratePin()
    {
        Save(_doc with { Pin = NewPin() });
        _server.Pin = PinEnabled ? _doc.Pin : null;
    }

    /// <summary>Takes effect on the next start.</summary>
    public void SetPort(int port) => Save(_doc with { Port = Math.Clamp(port, 1024, 65535) });

    // ── Requests (UI thread): the book decides, the REQUESTS list shows the waiting ones ──
    private readonly GuestRequests _requests = new();

    public void Dismiss(SongRequest request)
    {
        if (!ForgetFromBefore(request))
        {
            _requests.Dismiss(request.Id);
        }

        RefreshRequests();
    }

    public void Accept(SongRequest request)
    {
        if (ForgetFromBefore(request))
        {
            _carried[request.Song.Id] = request.Guest;
        }
        else
        {
            _requests.Accept(request.Id);
        }

        _playlist.Add(request.Song);
        RefreshRequests();
    }

    /// <summary>
    /// The request went straight into the Game Player (not the queue): accepted only now that it is loaded, so a load
    /// that failed or was cancelled leaves it waiting — the guest's phone goes from "waiting" to "you're up".
    /// </summary>
    public void AcceptLoaded(SongRequest request)
    {
        if (ForgetFromBefore(request))
        {
            _carried[request.Song.Id] = request.Guest;
        }
        else
        {
            _requests.Accept(request.Id);
            _requests.Observe(LoadedId);
        }

        RefreshRequests();
    }

    /// <summary>The guest who asked for a queued or on-stage song — the queue shows it so the DJ can call them up.</summary>
    public string? RequesterOf(string songId)
        => _requests.RequesterOf(songId, QueueIds(), _playlist.ActiveIndex, LoadedId) ?? CarriedRequester(songId);

    /// <summary>The song's requester is from before a restart: the name is kept, their phone no longer follows it.</summary>
    public bool IsRequestFromBefore(string songId)
        => _requests.RequesterOf(songId, QueueIds(), _playlist.ActiveIndex, LoadedId) is null && CarriedRequester(songId) is not null;

    private string? CarriedRequester(string songId)
        => _carried.TryGetValue(songId, out string? guest) && (songId == LoadedId || _playlist.Items.Any(s => s.Id == songId)) ? guest : null;

    private IReadOnlyList<string> QueueIds() => [.. _playlist.Items.Select(s => s.Id)];

    /// <summary>The song in the Game Player — the one on stage, wherever it was loaded from.</summary>
    private string? LoadedId => _playback.Song?.Id;

    private void OnStageChanged()
    {
        _requests.Observe(LoadedId);
        DropSungCarried();
        Changed?.Invoke();
    }

    // A name from before a restart belongs to that queue entry only: once the song left the queue and the stage, the
    // same song queued again later is nobody's request.
    private void DropSungCarried()
    {
        foreach (string id in _carried.Keys.Where(id => CarriedRequester(id) is null).ToList())
        {
            _carried.Remove(id);
        }
    }

    private void RefreshRequests()
    {
        Requests.Clear();
        foreach (GuestRequest r in _requests.Waiting)
        {
            if (_library.Songs.FirstOrDefault(s => s.Id == r.SongId) is { } song)
            {
                Requests.Add(WithAvailability(new SongRequest(r.Id, song, r.Guest, r.At)));
            }
        }

        foreach (SongRequest r in _before)
        {
            Requests.Add(WithAvailability(r));
        }

        SaveParty();
        Notify();
    }

    private SongRequest WithAvailability(SongRequest r)
        => _library.IsAvailable(r.Song.SourceId) ? r : r with { IsAvailable = false, UnavailableTip = _library.UnavailableTip(r.Song) };

    // ── Kept over a restart (settings/party.json): the queue with who requested what, and the waiting requests ──
    // Saved on every change, so a crash keeps them too. Restored ones are no longer connected to a phone: the new
    // session's GuestRequests does not know them, so phones do not list them and guests cannot cancel them.
    private const string PartyName = "party";
    private readonly List<SongRequest> _before = [];
    // Requester names of queued (or on-stage) songs that came from before a restart.
    private readonly Dictionary<string, string> _carried = [];
    private bool _partyRestored;

    private void RestoreParty()
    {
        SavedParty saved = _settings.Load(PartyName, SavedParty.Empty);
        Dictionary<string, Song> byId = [];
        if (saved.Queue is { Count: > 0 } || saved.Requests is { Count: > 0 })
        {
            foreach (Song s in _library.Songs)
            {
                byId.TryAdd(s.Id, s);
            }
        }

        var (queue, requests) = saved.Restore(byId.GetValueOrDefault);
        foreach ((Song song, string? guest) in queue)
        {
            if (guest is not null)
            {
                _carried[song.Id] = guest;
            }

            _playlist.Add(song);
        }

        foreach ((Song song, SavedRequest r) in requests)
        {
            _before.Add(new SongRequest("before-" + _before.Count, song, r.Guest, r.At, FromBefore: true));
        }

        _partyRestored = true;
        if (queue.Count > 0 || requests.Count > 0)
        {
            _log.LogInformation("Party kept from the last run: {Queue} queued, {Requests} requests", queue.Count, requests.Count);
            RefreshRequests();
        }
    }

    private bool ForgetFromBefore(SongRequest request) => request.FromBefore && _before.RemoveAll(b => b.Id == request.Id) > 0;

    private void SaveParty()
    {
        if (!_partyRestored)
        {
            return;
        }

        DropSungCarried();
        List<SavedRequest> waiting = [.. _requests.Waiting.Select(r => new SavedRequest(r.SongId, r.Guest, r.At)), .. _before.Select(r => new SavedRequest(r.Song.Id, r.Guest, r.At))];
        SavedParty party = new([.. _playlist.Items.Select(s => new SavedQueueEntry(s.Id, RequesterOf(s.Id)))], waiting);
        try
        {
            _settings.Save(PartyName, party);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not keep the queue for the next start");
        }
    }

    // ── ISongbookBackend (Kestrel threads) ─────────────────────────────

    // ── Catalog for the phones (they search and filter it themselves) ──
    private int _libraryVersion = 1;
    private readonly SongMarksService _marks;
    private readonly LoadFailureService _failures;
    // Broken or blacklisted (DJ's marks) or not loadable: never offered to guests, requests for them refused. Swapped whole on the UI thread, read by the server.
    private volatile IReadOnlySet<string> _notOffered = new HashSet<string>();

    public int LibraryVersion => Volatile.Read(ref _libraryVersion);

    // Library changed, or a source came or went: phones fetch the catalog again on their next status check.
    private void OnLibraryChanged() => Interlocked.Increment(ref _libraryVersion);

    /// <summary>
    /// Only what can be played now — no songs from unplugged drives, no USDB while offline — and plays well: no songs
    /// marked broken or blacklisted, or that could not be loaded.
    /// </summary>
    public SongbookCatalog Catalog()
        => SongbookCatalog.Build(_library.Songs.Where(s => _library.IsAvailable(s.SourceId)), _notOffered);

    private void UpdateNotOffered()
    {
        HashSet<string> ids = [.. _marks.BrokenIds, .. _marks.BlacklistedIds, .. _failures.SongIds];
        if (!ids.SetEquals(_notOffered))
        {
            _notOffered = ids;
            OnLibraryChanged();   // phones fetch the catalog again
        }
    }

    public async Task<string?> YouTubeIdAsync(string songId, CancellationToken ct)
    {
        Song? song = _library.Songs.FirstOrDefault(s => s.Id == songId);
        if (song is null)
        {
            return null;
        }

        if (song.HasYouTube)
        {
            return song.YouTubeId;
        }

        if (song.UsdbId is not { } usdbId)
        {
            return null;
        }

        try
        {
            string txt = await _usdb.GetSongTxtAsync(usdbId, song.UsdbMtime, ct).ConfigureAwait(false);
            return UltraStarParser.ParseHeader(txt).YouTubeId;
        }
        catch (Exception ex) when (ex is UsdbException or HttpRequestException or IOException)
        {
            // The library's id, not the one the phone sent (same value, but nothing from a request reaches the log).
            _log.LogInformation("Songbook preview: no YouTube id for {Song} ({Error})", song.Id, ex.Message);
            return null;
        }
    }

    public Task<SongbookDjState> DjStateAsync() => Dispatcher.UIThread.InvokeAsync(BuildDjState).GetTask();

    public Task<SongbookDjResult> DjActionAsync(SongbookDjAction action)
        => Dispatcher.UIThread.InvokeAsync(() => RunDjActionAsync(action));

    private SongbookDjState BuildDjState()
    {
        Song? current = _playback.Song;
        HashSet<int> selected = _playback.ActivePlayers().Select(p => p.Id).ToHashSet();
        SongbookDjSong Row(Song song, bool available = true, bool blacklisted = false, bool isNext = false)
            => new(song.Id, song.Title, song.Artist, RequesterOf(song.Id), available, blacklisted, isNext);
        SongbookDjSong RequestRow(SongRequest request)
            => new(request.Id, request.Song.Title, request.Song.Artist, request.Guest, request.IsAvailable, false, false);
        Dictionary<int, int> voices = _playback.Singers().ToDictionary(s => s.PlayerId,
            s => s.Voice == DuetVoices.BothVoices ? 0 : s.Voice);

        return new SongbookDjState(
            _playback.State.ToString().ToLowerInvariant(), current?.Title, current?.Artist, _playback.IsDuet,
            _playback.Mode.ToString(),
            _playback.HasSeparateTrackMix, _playback.VocalsGain, _playback.InstrumentalGain,
            _playback.CanLoad, _playback.CanPlay, _playback.CanPause, _playback.CanResume,
            _playback.CanStop, _playback.CanHome, _playback.CanPreview, RequestsOpen, _playback.IsLoadingSong,
            !_playback.IsBusy && _playback.State is not (PlaybackState.Countdown or PlaybackState.Playing or PlaybackState.Paused),
            _playback.Speed, _outputs.Game.Gain, LibraryVersion,
            [.. _playlist.Items.Select((s, i) => Row(s, _library.IsAvailable(s.SourceId), _marks.BlacklistedIds.Contains(s.Id), i == _playlist.ActiveIndex + 1))],
            [.. Requests.Select(RequestRow)],
            [.. _playback.AvailablePlayers().Select(p => _players.Get(p.Id)).Select(p => new SongbookDjPlayer(p.Id, p.Name,
                selected.Contains(p.Id), Math.Min(1, p.MixGain), p.MixMuted, voices.GetValueOrDefault(p.Id, -2)))]);
    }

    private async Task<SongbookDjResult> RunDjActionAsync(SongbookDjAction command)
    {
        switch ((command.Action ?? "").Trim().ToLowerInvariant())
        {
            case "load":
            case "queue":
                if (PlayableSong(command.SongId) is not { } song)
                {
                    return DjRefused(L.T("guest.gone"));
                }

                if (string.Equals(command.Action, "queue", StringComparison.OrdinalIgnoreCase))
                {
                    _playlist.Add(song);
                    return DjOk();
                }

                return await LoadDjSongAsync(song).ConfigureAwait(true);

            case "load-next":
                if (_playlist.Next is not { } next)
                {
                    return DjRefused(L.T("queue.queue_empty_add_songs"));
                }

                return await LoadQueuedSongAsync(next, command.ConfirmBlacklisted == true).ConfigureAwait(true);

            case "load-queue":
                if (_playlist.Items.FirstOrDefault(s => s.Id == command.SongId) is not { } queued)
                {
                    return DjRefused(L.T("guest.gone"));
                }

                return await LoadQueuedSongAsync(queued, command.ConfirmBlacklisted == true).ConfigureAwait(true);

            case "accept-request":
            case "load-request":
                SongRequest? request = Requests.FirstOrDefault(r => r.Id == command.RequestId);
                if (request is null || !request.IsAvailable || PlayableSong(request.Song.Id) is null)
                {
                    return DjRefused(L.T("guest.gone"));
                }

                if (string.Equals(command.Action, "accept-request", StringComparison.OrdinalIgnoreCase))
                {
                    Accept(request);
                    return DjOk();
                }

                SongbookDjResult requestLoad = await LoadDjSongAsync(request.Song).ConfigureAwait(true);
                if (requestLoad.Ok)
                {
                    AcceptLoaded(request);
                }

                return requestLoad;

            case "dismiss-request":
                if (Requests.FirstOrDefault(r => r.Id == command.RequestId) is not { } dismissed)
                {
                    return DjRefused(L.T("guest.too_late"));
                }

                Dismiss(dismissed);
                return DjOk();

            case "remove-queue":
                return _playlist.Remove(command.SongId ?? "") ? DjOk() : DjRefused(L.T("guest.gone"));
            case "move-up":
                _playlist.MoveUp(command.SongId ?? "");
                return DjOk();
            case "move-down":
                _playlist.MoveDown(command.SongId ?? "");
                return DjOk();
            case "clear-queue":
                _playlist.Clear();
                return DjOk();

            case "players":
                return _playback.State is not (PlaybackState.Countdown or PlaybackState.Playing or PlaybackState.Paused)
                    && command.PlayerIds is { Length: <= 4 } ids && _playback.SetSingerSelection(ids)
                    ? DjOk()
                    : DjRefused(L.T("game_player.players_changed_assign_voices"));

            case "duet-voices":
                if (!_playback.IsDuet || _playback.State is PlaybackState.Countdown or PlaybackState.Playing or PlaybackState.Paused
                    || command.Voice1PlayerIds is not { Length: <= 4 } voice1
                    || command.Voice2PlayerIds is not { Length: <= 4 } voice2)
                {
                    return DjRefused(L.T("game_player.players_changed_assign_voices"));
                }

                int[] assigned = [.. voice1, .. voice2];
                IReadOnlySet<int> activePlayers = _playback.ActivePlayers().Select(p => p.Id).ToHashSet();
                if (assigned.Length == 0 || assigned.Distinct().Count() != assigned.Length
                    || assigned.Any(id => !activePlayers.Contains(id)))
                {
                    return DjRefused(L.T("game_player.players_changed_assign_voices"));
                }

                _playback.SetDuetChoice(assigned.Length == 1
                    ? DuetChoice.Solo(assigned[0])
                    : new DuetChoice(voice1, voice2));
                _playback.ConfirmSingers();
                return DjOk();

            case "requests":
                if (command.Open is not { } requestsOpen)
                {
                    return DjRefused(L.T("guest.send_failed"));
                }

                SetRequestsOpen(requestsOpen);
                return DjOk();
            case "speed":
                if (_playback.Mode == PlaybackMode.SpeedRound)
                {
                    return DjRefused(L.T("dj.speed_round_controls_speed"));
                }

                if (command.Value is not { } speed || speed is < 0.5 or > 2.0)
                {
                    return DjRefused(L.T("game_player.speed_tip"));
                }

                _playback.SetSpeed(speed);
                return DjOk();
            case "mode":
                if (command.Mode is not { } mode || !TryPlaybackMode(mode, out PlaybackMode playbackMode))
                {
                    return DjRefused(L.T("dj.playback_mode"));
                }

                _playback.SetMode(playbackMode);
                return DjOk();
            case "gain":
                if (command.Value is not { } gain || gain is < 0 or > 1)
                {
                    return DjRefused(L.T("game_player.song_knob"));
                }

                _outputs.SetGameGain(gain);
                return DjOk();
            case "vocals-gain":
                if (!_playback.HasSeparateTrackMix || command.Value is not { } vocalsGain || vocalsGain is < 0 or > 1)
                {
                    return DjRefused(L.T("dj.vocals"));
                }

                _playback.SetVocalsGain(vocalsGain);
                return DjOk();
            case "instrumental-gain":
                if (!_playback.HasSeparateTrackMix || command.Value is not { } instrumentalGain || instrumentalGain is < 0 or > 1)
                {
                    return DjRefused(L.T("dj.instrumental"));
                }

                _playback.SetInstrumentalGain(instrumentalGain);
                return DjOk();
            case "mic-gain":
                if (command.PlayerId is not { } gainPlayer || command.Value is not { } playerGain
                    || playerGain is < 0 or > 1 || !SingerAvailable(gainPlayer))
                {
                    return DjRefused(L.T("game_player.mix_knob"));
                }

                _players.Update(gainPlayer, p => p with { MixGain = Math.Round(playerGain, 2) });
                return DjOk();
            case "mic-mute":
                if (command.PlayerId is not { } mutePlayer || command.Muted is not { } muted || !SingerAvailable(mutePlayer))
                {
                    return DjRefused(L.T("game_player.mute_speakers"));
                }

                _players.Update(mutePlayer, p => p with { MixMuted = muted });
                return DjOk();

            case "play":
                if (_playback.IsDuet && !_playback.SingersConfirmed)
                {
                    _playback.ConfirmSingers();
                }

                await _playback.PlayAsync().ConfigureAwait(true);
                return _playback.State == PlaybackState.Countdown ? DjOk() : DjRefused(L.T("game_player.play"));
            case "pause":
                if (!_playback.CanPause)
                {
                    return DjRefused(L.T("game_player.pause"));
                }

                _playback.Pause();
                return DjOk();
            case "resume":
                if (!_playback.CanResume)
                {
                    return DjRefused(L.T("game_player.resume"));
                }

                _playback.Resume();
                return DjOk();
            case "stop":
                if (!_playback.CanStop)
                {
                    return DjRefused(L.T("game_player.stop_show_scores"));
                }

                _playback.Stop();
                return DjOk();
            case "cancel-load":
                if (!_playback.IsLoadingSong)
                {
                    return DjRefused(L.T("player.cancel_loading"));
                }

                _playback.CancelLoad();
                return DjOk();
            case "home":
                if (!_playback.CanHome)
                {
                    return DjRefused(L.T("game_player.status_ready"));
                }

                await _playback.HomeAsync().ConfigureAwait(true);
                return DjOk();
            case "preview":
                if (!_playback.CanPreview)
                {
                    return DjRefused(L.T("game_player.show_get_ready_screen"));
                }

                await _playback.PreviewAsync().ConfigureAwait(true);
                return DjOk();

            default:
                return DjRefused(L.T("guest.send_failed"));
        }
    }

    private Song? PlayableSong(string? id)
        => !string.IsNullOrWhiteSpace(id) && !_notOffered.Contains(id)
            ? _library.Songs.FirstOrDefault(s => s.Id == id && _library.IsAvailable(s.SourceId))
            : null;

    private bool SingerAvailable(int id) => _playback.AvailablePlayers().Any(p => p.Id == id);

    private static bool TryPlaybackMode(string mode, out PlaybackMode playbackMode)
    {
        playbackMode = mode switch
        {
            "normal" => PlaybackMode.Normal,
            "no-lyrics" => PlaybackMode.NoLyrics,
            "first-word" => PlaybackMode.FirstWord,
            "word-blackout" => PlaybackMode.WordBlackout,
            "speed-round" => PlaybackMode.SpeedRound,
            _ => (PlaybackMode)(-1),
        };
        return Enum.IsDefined(playbackMode);
    }

    private async Task<SongbookDjResult> LoadDjSongAsync(Song song)
    {
        if (!_playback.CanLoad)
        {
            return DjRefused(L.T("game_player.load_blocked"));
        }

        try
        {
            await _playback.LoadAsync(song).ConfigureAwait(true);
            return _playback.Song?.Id == song.Id ? DjOk() : DjRefused(L.T("game_player.cannot_load"));
        }
        catch (SongLoadException ex)
        {
            return DjRefused(ex.Message);
        }
    }

    private async Task<SongbookDjResult> LoadQueuedSongAsync(Song song, bool confirmBlacklisted)
    {
        if (!_library.IsAvailable(song.SourceId))
        {
            return DjRefused(L.T("guest.gone"));
        }

        if (_marks.BlacklistedIds.Contains(song.Id) && !confirmBlacklisted)
        {
            return DjRefused(L.T("library.blacklisted_tip"));
        }

        SongbookDjResult result = await LoadDjSongAsync(song).ConfigureAwait(true);
        if (result.Ok)
        {
            _playlist.Remove(song.Id);
        }

        return result;
    }

    private static SongbookDjResult DjOk() => new(true, null);
    private static SongbookDjResult DjRefused(string message) => new(false, message);

    // Everything below reads or changes the queue and the request book: done on the UI thread, which owns both.
    public Task<SongbookState> StateAsync(string? clientId) => Dispatcher.UIThread.InvokeAsync(() => BuildState(clientId)).GetTask();

    private SongbookState BuildState(string? clientId)
    {
        Song? now = _playback.State is PlaybackState.Countdown or PlaybackState.Playing or PlaybackState.Paused ? _playback.Song : null;
        IReadOnlyList<string> ids = QueueIds();
        int active = _playlist.ActiveIndex;
        IReadOnlyList<SongbookSong> queue = _playlist.Items.Skip(active + 1).Take(5).Select(ToGuestSong).ToList();

        // Songs nobody should request again right now: on stage, queued, or waiting for the DJ.
        Dictionary<string, string> taken = [];
        foreach (GuestRequest r in _requests.Waiting)
        {
            taken[r.SongId] = "requested";
        }

        foreach (SongRequest r in _before)
        {
            taken[r.Song.Id] = "requested";
        }

        for (int i = active + 1; i < ids.Count; i++)
        {
            taken[ids[i]] = i == active + 1 ? "upnext" : $"queue|{i - active}";
        }

        if (LoadedId is { } loaded)
        {
            taken[loaded] = "onstage";
        }

        List<SongbookMine> mine = [];
        if (clientId is not null)
        {
            foreach (GuestRequest r in _requests.Of(clientId).Reverse())
            {
                GuestRequestStatus status = GuestRequests.StatusOf(r, ids, active, LoadedId, out int position);
                Song? song = _library.Songs.FirstOrDefault(s => s.Id == r.SongId);
                mine.Add(new SongbookMine(r.Id, r.SongId, song?.Title ?? "", song?.Artist ?? "", StatusText(status, position), status == GuestRequestStatus.Waiting));
            }
        }

        return new SongbookState(now is null ? null : ToGuestSong(now), queue, _library.Songs.Count, LibraryVersion, mine, taken, RequestsOpen, _session,
            !_doc.PublicLink);
    }

    // Codes; the guest page words them in the phone's language ("status_queue": "In the queue #{0}").
    private static string StatusText(GuestRequestStatus status, int position) => status switch
    {
        GuestRequestStatus.Waiting => "waiting",
        GuestRequestStatus.Queued => position == 1 ? "upnext" : $"queue|{position}",
        GuestRequestStatus.OnStage => "onstage_now",
        GuestRequestStatus.Sung => "sung",
        _ => "declined",
    };

    // New on every start: a phone that sees it change knows its earlier requests are no longer shown ("restarted").
    private readonly string _session = Guid.NewGuid().ToString("N")[..12];

    public IReadOnlyList<(string Code, string Name)> GuestLanguages() => [.. Translations.Languages.Select(l => (l.Code, l.NativeName))];

    /// <summary>The guest and mobile DJ page texts in the first language the phone asks for that the app has.</summary>
    public (string Language, IReadOnlyDictionary<string, string> Texts) GuestTexts(string? acceptLanguages)
    {
        string code = (acceptLanguages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(';')[0].Split('-')[0].ToLowerInvariant())
            .FirstOrDefault(l => Translations.Languages.Any(x => x.Code == l)) ?? Translations.English;
        Dictionary<string, string> texts = [];
        string[] prefixes = ["guest.", "dj.", "duet.", "game_player.", "queue.", "display.", "songbook.", "player.", "library."];
        foreach ((string key, string english, string? text) in Translations.Instance.Entries(code)
            .Where(e => prefixes.Any(prefix => e.Key.StartsWith(prefix, StringComparison.Ordinal))))
        {
            string outputKey = key.StartsWith("guest.", StringComparison.Ordinal) ? key["guest.".Length..] : key;
            texts[outputKey] = string.IsNullOrWhiteSpace(text) ? english : text;
        }

        return (code, texts);
    }

    public Task<SongbookRequestResult> RequestAsync(string songId, string guestName, string clientId) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        Song? song = _library.Songs.FirstOrDefault(s => s.Id == songId);
        if (song is null || !_library.IsAvailable(song.SourceId) || _notOffered.Contains(song.Id))
        {
            return new SongbookRequestResult(false, true, null);
        }

        if (!RequestsOpen)
        {
            return new SongbookRequestResult(false, false, "closed");
        }

        // Asked for before a restart: still waiting with the DJ, just no longer on anyone's phone.
        if (_before.FirstOrDefault(b => b.Song.Id == songId) is { } before)
        {
            return new SongbookRequestResult(false, false, $"requested_by|{before.Guest}");
        }

        RequestOutcome outcome = _requests.Add(songId, guestName, clientId, DateTime.Now, QueueIds(), _playlist.ActiveIndex, LoadedId);
        if (outcome.Request is null)
        {
            return new SongbookRequestResult(false, false, outcome.Refusal);
        }

        RefreshRequests();
        _notifications.Request(L.F("songbook.wants_to_sing", guestName), $"{song.Artist} – {song.Title}");
        return new SongbookRequestResult(true, false, null);
    }).GetTask();

    public Task<bool> CancelAsync(string requestId, string clientId) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        if (!_requests.Cancel(requestId, clientId))
        {
            return false;
        }

        RefreshRequests();
        return true;
    }).GetTask();

    private SongbookSong ToGuestSong(Song s) => new(s.Id, s.Artist, s.Title, s.Year, s.Language, _library.SourceLabel(s.SourceId));

    private void Save(SongbookDocument doc)
    {
        _doc = doc;
        _settings.Save(SettingsName, _doc);
        Notify();
    }

    private void Notify()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Changed?.Invoke();
        }
        else
        {
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
        }
    }

    private static string NewPin() => RandomNumberGenerator.GetInt32(0, 10000).ToString("0000", System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask DisposeAsync()
    {
        await StopTunnelAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
    }

    public sealed record SongbookDocument(int Port, bool PinEnabled, string Pin, bool AutoStart)
    {
        /// <summary>Stored inverted so settings files from before the switch keep requests open.</summary>
        public bool RequestsClosed { get; init; }
        /// <summary>Guests connect via the public link instead of the Wi-Fi (default Wi-Fi: no internet needed).</summary>
        public bool PublicLink { get; init; }

        /// <summary>A first start uses the public link: guests' phones need no access to the party's Wi-Fi.</summary>
        public static SongbookDocument Default() => new(4747, false, NewPin(), false) { PublicLink = true };
    }
}
