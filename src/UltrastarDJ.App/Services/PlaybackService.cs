using System.Runtime;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using UltrastarDJ.Audio;
using UltrastarDJ.Audio.Mics;
using UltrastarDJ.Core.Displays;
using UltrastarDJ.Core.Game;
using UltrastarDJ.Core.Playback;
using UltrastarDJ.Core.Players;
using UltrastarDJ.Core.Songs;
using UltrastarDJ.Core.Timing;
using UltrastarDJ.Infrastructure.Library;
using UltrastarDJ.Media;
using UltrastarDJ.App.Localization;

namespace UltrastarDJ.App.Services;

/// <summary>What a beamer needs per frame.</summary>
public readonly record struct GameTickInfo(double PositionSec, double Beat);

/// <summary>
/// Transport state machine for the game channel (docs/03-game-engine.md). Single source of truth; the DJ
/// window drives it, beamers observe it. Runs the 60 Hz game tick while playing.
/// </summary>
public sealed class PlaybackService : IDisposable
{
    private static readonly TimeSpan TickPeriod = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan SpeedRoundUpdatePeriod = TimeSpan.FromMilliseconds(100);
    private const double SpeedRoundMax = 2.0;
    private const int SpeedRoundCycles = 3;
    // Songs play to #END or the end of the media; this only applies when neither is known.
    private const double TailWithoutKnownEndSec = 4.0;

    private readonly MediaService _media;
    private readonly AudioInputService _audio;
    private readonly PlayersService _players;
    private readonly IDisplayService _displays;
    private readonly AppSettingsService _settings;
    private readonly SongResolver _resolver;
    private readonly OutputsService _outputs;
    private readonly LoadFailureService _failures;
    private readonly LibraryService _library;
    private readonly YtDlpService _ytDlp;
    private readonly NotificationService _notifications;
    private readonly ThumbnailService _thumbnails;
    private readonly ILogger<PlaybackService> _log;
    private readonly HashSet<DisplayId> _countdownDone = [];
    private HashSet<int>? _singerSelection;
    private double _preferredVocalsGain = 1;
    private double _preferredInstrumentalGain;
    private CancellationTokenSource? _tickCts;
    private Task? _tickLoop;
    private PlaybackState _state = PlaybackState.Idle;

    public PlaybackService(MediaService media, AudioInputService audio, PlayersService players, IDisplayService displays, AppSettingsService settings, SongResolver resolver,
        OutputsService outputs, LoadFailureService failures, LibraryService library, YtDlpService ytDlp, NotificationService notifications, ThumbnailService thumbnails, ILogger<PlaybackService> log)
    {
        _media = media;
        _audio = audio;
        _players = players;
        _displays = displays;
        _settings = settings;
        _resolver = resolver;
        _outputs = outputs;
        _failures = failures;
        _library = library;
        _ytDlp = ytDlp;
        _notifications = notifications;
        _thumbnails = thumbnails;
        _log = log;
        _media.Game.EndReached += () => Dispatcher.UIThread.Post(() => { if (State is PlaybackState.Playing or PlaybackState.Paused) { Stop(); } });
        _media.Game.ErrorOccurred += e => Dispatcher.UIThread.Post(() => OnPlaybackError(e));
        _audio.GameMicLost += OnGameMicLost;
        _outputs.GameOutputLost += OnGameOutputLost;
        _displays.OpenStateChanged += OnDisplayOpenStateChanged;
        _displays.ScreenLost += OnDisplayScreenLost;
    }

    /// <summary>The game media failed (stream dropped, YouTube refused): stop and tell the DJ why.</summary>
    private void OnPlaybackError(string error)
    {
        LastError = error;
        if (State is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Countdown)
        {
            Stop();
            // A pulled USB drive shows up as an mpv read error; tell the DJ what actually happened.
            if (Song is { UsdbId: null } song && !_library.IsReachableNow(song.SourceId))
            {
                _notifications.ShowError(L.T("playback.stopped"), L.F("playback.drive_removed", _library.SourceLabel(song.SourceId)), error);
                return;
            }

            PlaybackError explained = PlaybackError.Explain(error);
            bool youTube = Plan?.Audio.Source is MediaSource.YouTube;
            _ytDlp.ShowError(L.T("playback.stopped"), [explained.Reason], explained.YtDlpMayHelp || youTube && explained.Reason == PlaybackError.Explain("").Reason, explained.Details);
        }
    }

    /// <summary>Raised on the UI thread.</summary>
    public event Action<PlaybackState>? StateChanged;
    /// <summary>Raised on the tick thread ~60×/s while playing. Handlers marshal themselves.</summary>
    public event Action<GameTickInfo>? Ticked;
    /// <summary>Raised on the tick thread right after <see cref="Ticked"/>.</summary>
    public event Action<IReadOnlyList<PitchTick>>? PitchTicked;

    public PlaybackState State
    {
        get => _state;
        private set
        {
            if (_state == value)
            {
                return;
            }

            _state = value;
            _log.LogInformation("Playback → {State}", value);
            StateChanged?.Invoke(value);
        }
    }

    public Song? Song { get; private set; }
    public bool HasSeparateTrackMix => _media.Game.HasSeparateTrackMix;
    public double VocalsGain => _media.Game.VocalsGain;
    public double InstrumentalGain => _media.Game.InstrumentalGain;
    public event Action? TrackMixChanged;

    public void SetVocalsGain(double gain)
    {
        if (!HasSeparateTrackMix)
        {
            return;
        }

        _media.Game.VocalsGain = gain;
        _preferredVocalsGain = Math.Clamp(gain, 0, 1);
        TrackMixChanged?.Invoke();
    }

    public void SetInstrumentalGain(double gain)
    {
        if (!HasSeparateTrackMix)
        {
            return;
        }

        _media.Game.InstrumentalGain = gain;
        _preferredInstrumentalGain = Math.Clamp(gain, 0, 1);
        TrackMixChanged?.Invoke();
    }

    /// <summary>The loaded song has two voices.</summary>
    public bool IsDuet => Song?.Notes is { Count: > 1 };

    /// <summary>The DJ's pick of who sings each voice of the loaded duet (null: the first two set up). Reset per song.</summary>
    public DuetChoice? DuetChoice { get; private set; }

    /// <summary>Raised when the duet singers were picked again.</summary>
    public event Action? DuetChoiceChanged;

    /// <summary>Raised when the singers selected for the next song change.</summary>
    public event Action? SingerSelectionChanged;

    public void SetDuetChoice(DuetChoice? choice)
    {
        DuetChoice = choice;
        DuetChoiceChanged?.Invoke();
    }

    // The setup the DJ last saw and confirmed (popup closed, or the one-singer note shown): who is on which display,
    // and who sings which voice.
    private string? _confirmedSetup;

    /// <summary>
    /// The duet's setup is still the one the DJ confirmed. False after a player was added, removed or moved between
    /// displays, or a singer lost their mic: the DJ is asked again (on closing that panel, at the latest at Play).
    /// </summary>
    public bool SingersConfirmed => !IsDuet || _confirmedSetup == SetupKey();

    public void ConfirmSingers()
    {
        _confirmedSetup = SetupKey();
        DuetChoiceChanged?.Invoke();
    }

    // "1@Beamer1 4@Beamer2 | 1:0 4:1" — players set up per open display, then the singers and their voices.
    private string SetupKey()
    {
        IEnumerable<string> placed = new[] { DisplayId.Beamer1, DisplayId.Beamer2 }
            .Where(Shows)
            .SelectMany(d => _displays.PlayersOn(d).Where(id => _players.Get(id).Mic is not null).Order().Select(id => $"{id}@{d}"));
        return $"{string.Join(' ', placed)} | {string.Join(' ', Singers().Select(s => $"{s.PlayerId}:{s.Voice}"))}";
    }

    /// <summary>Who sings the loaded song and which voice, as it stands now (players set up, the DJ's duet pick).</summary>
    public IReadOnlyList<(int PlayerId, int Voice)> Singers()
        => Song?.Notes is { } notes ? DuetVoices.Singers([.. ActivePlayers().Select(p => p.Id)], notes.Count, DuetChoice) : [];

    /// <summary>Song picture (cover, YouTube thumbnail, background) — get ready, countdown, score, Game Player box.</summary>
    public Bitmap? Picture { get; private set; }

    /// <summary>Backdrop (background, cover) behind the game for songs without video.</summary>
    public Bitmap? Backdrop { get; private set; }

    /// <summary>UI thread: <see cref="Picture"/> / <see cref="Backdrop"/> changed (they load after the song).</summary>
    public event Action? PicturesChanged;
    public MediaPlan? Plan { get; private set; }
    public GameSession? Session { get; private set; }

    /// <summary>Playing span of the current song (start/end in game time) — beamer times and progress, auto-stop.</summary>
    public SongTimeline? Timeline { get; private set; }
    public IGameClock? Clock => _media.Game.Clock;
    public Difficulty Difficulty => _settings.Difficulty;
    /// <summary>
    /// What the audience hears now: the clock minus the game output's latency (Bluetooth speakers play 200+ ms
    /// later than mpv decodes). Beamers draw this and the scorer judges against it (Core.Timing.LatencyModel).
    /// </summary>
    public double GamePositionSec => LatencyModel.DisplaySec(Clock?.PositionSec ?? 0, _outputs.GameLatencyMs, Speed);

    /// <summary>"0.75×" — the speed button's label and the displays' badge.</summary>
    public static string SpeedLabel(double speed) => speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×";

    /// <summary>Playback speed of the song (1 = normal; slower to practise, the pitch stays). Back to 1 for every new song.</summary>
    public double Speed { get; private set; } = 1.0;
    public PlaybackMode Mode { get; private set; }

    /// <summary>The speed changed (UI thread).</summary>
    public event Action? SpeedChanged;
    public event Action? ModeChanged;

    public void SetMode(PlaybackMode mode)
    {
        if (Mode == mode)
        {
            return;
        }

        bool wasSpeedRound = Mode == PlaybackMode.SpeedRound;
        Mode = mode;
        if (Session is { } session)
        {
            session.Mode = mode;
        }

        if (mode == PlaybackMode.SpeedRound)
        {
            SetSpeed(1.0);
        }
        else if (wasSpeedRound)
        {
            SetSpeed(1.0);
        }

        ModeChanged?.Invoke();
    }

    public void SetSpeed(double speed)
    {
        speed = Math.Clamp(speed, 0.5, 2.0);
        if (Math.Abs(speed - Speed) < 0.001)
        {
            return;
        }

        Speed = speed;
        _media.Game.Speed = speed;
        if (Session is { } session)
        {
            session.Speed = speed;
        }

        _log.LogInformation("Speed {Speed}×", speed);
        SpeedChanged?.Invoke();
    }
    public string? LastError { get; private set; }
    public bool IsBusy { get; private set; }

    // A song still loading never blocks the next one: loading another cancels it (LoadAsync).
    public bool CanLoad => State is PlaybackState.Idle or PlaybackState.Loaded or PlaybackState.Preview or PlaybackState.Score && (!IsBusy || IsLoadingSong);

    /// <summary>A song is being loaded (the ✕ in the Game Player cancels it).</summary>
    public bool IsLoadingSong => _loadCts is not null;

    private CancellationTokenSource? _loadCts;
    private Task _loading = Task.CompletedTask;

    /// <summary>The ✕ while loading: the load stops, the player is empty again.</summary>
    public void CancelLoad() => _loadCts?.Cancel();

    // Single-screen mode opens Display 1 itself when the song starts.
    public bool AnyDisplayOpen => _displays.IsSingleScreen || _displays.IsOpen(DisplayId.Beamer1) || _displays.IsOpen(DisplayId.Beamer2);

    /// <summary>A display the singers will see: open, or Display 1 in single-screen mode (it opens for the song).</summary>
    private bool Shows(DisplayId id) => _displays.IsOpen(id) || (_displays.IsSingleScreen && id == DisplayId.Beamer1);
    public bool CanPlay => PlaybackRules.CanPlay(State, AnyDisplayOpen) && !IsBusy;
    public bool CanPreview => PlaybackRules.CanGetReady(State, AnyDisplayOpen);
    public bool CanHome => PlaybackRules.CanHome(State);
    public bool CanPause => PlaybackRules.CanPause(State);
    public bool CanResume => PlaybackRules.CanResume(State);
    public bool CanStop => PlaybackRules.CanStop(State);

    /// <summary>Players currently selected to sing; stale choices reset to every available singer.</summary>
    public IReadOnlyList<PlayerConfig> ActivePlayers()
    {
        IReadOnlyList<PlayerConfig> available = AvailablePlayers();
        if (_singerSelection is null)
        {
            return available;
        }

        HashSet<int> availableIds = available.Select(p => p.Id).ToHashSet();
        if (_singerSelection.Any(id => !availableIds.Contains(id)))
        {
            // A prior song's full singer choice is no longer possible, so use all current singers going forward.
            _singerSelection = null;
            SingerSelectionChanged?.Invoke();
            return available;
        }

        return [.. available.Where(p => _singerSelection.Contains(p.Id))];
    }

    /// <summary>Players with a microphone assigned to a currently visible display.</summary>
    public IReadOnlyList<PlayerConfig> AvailablePlayers()
    {
        HashSet<int> onOpenDisplays = [];
        foreach (DisplayId id in (ReadOnlySpan<DisplayId>)[DisplayId.Beamer1, DisplayId.Beamer2])
        {
            if (Shows(id))
            {
                onOpenDisplays.UnionWith(_displays.PlayersOn(id));
            }
        }

        return _players.All.Where(p => p.Mic is not null && onOpenDisplays.Contains(p.Id)).ToList();
    }

    /// <summary>Sets the singers for this and following songs; an empty selection means all available singers.</summary>
    public bool SetSingerSelection(IReadOnlyCollection<int> playerIds)
    {
        IReadOnlySet<int> available = AvailablePlayers().Select(p => p.Id).ToHashSet();
        if (playerIds.Any(id => !available.Contains(id)))
        {
            return false;
        }

        _singerSelection = playerIds.Count == 0 ? null : playerIds.ToHashSet();
        SingerSelectionChanged?.Invoke();
        return true;
    }

    /// <summary>Validates, parses notes, resolves media and loads the game channel. Ends in Loaded (or throws).</summary>
    public async Task LoadAsync(Song song, CancellationToken ct = default)
    {
        // Reset practice speed on each load. Speed round ramps up from normal speed when the song starts.
        SetSpeed(1.0);
        // A song still loading (a slow connection, a stuck stream) gives way to this one.
        if (_loadCts is { } running)
        {
            running.Cancel();
            try
            {
                await _loading;
            }
            catch (Exception)
            {
                // Its own caller reports how it ended.
            }
        }

        if (!CanLoad)
        {
            return;
        }

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loadCts = cts;
        Task loading = LoadCoreAsync(song, cts.Token);
        _loading = loading;
        try
        {
            await loading;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled (✕, or another song): nothing half-loaded stays — the player is empty.
            _log.LogInformation("Load of {Song} cancelled", song.Title);
            await ClearCoreAsync();
            State = PlaybackState.Idle;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
            }
        }
    }

    private async Task LoadCoreAsync(Song song, CancellationToken ct)
    {
        IsBusy = true;
        LastError = null;
        MediaPlan? plan = null;
        try
        {
            if (State != PlaybackState.Idle)
            {
                await ClearCoreAsync();
            }

            Song loaded = await _resolver.ResolveAsync(song, ct);

            bool instrumentalOnly = loaded.VocalsPath is null && loaded.AudioPath is null && loaded.VideoPath is null && loaded.YouTubeId is null;
            plan = ResolvePlan(loaded, _preferredVocalsGain, _preferredInstrumentalGain, instrumentalOnly);

            await _media.Game.LoadAsync(plan, ct);
            Song = loaded;
            DuetChoice = null;   // a new song: the DJ picks its duet singers again
            _confirmedSetup = null;
            Plan = plan;
            State = PlaybackState.Loaded;
            _ = LoadPicturesAsync(loaded);
            _failures.Loaded(song);
        }
        catch (SongLoadException ex) when (ex.SongProblem)
        {
            _failures.Failed(song, ex.Reasons[0]);
            throw;
        }
        catch (MediaException ex)
        {
            LastError = ex.Message;
            SongLoadException explained = Explain(ex, plan, _ytDlp.CurrentVersion);
            if (explained.SongProblem)
            {
                _failures.Failed(song, explained.Reasons[0]);
            }

            throw explained;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static MediaPlan ResolvePlan(Song song, double vocalsGain, double instrumentalGain, bool instrumentalOnly)
    {
        bool separateTracks = song.VocalsPath is not null && song.InstrumentalPath is not null;
        string? audioPath = separateTracks ? song.VocalsPath : song.VocalsPath ?? song.AudioPath;
        if (instrumentalOnly)
        {
            audioPath = song.InstrumentalPath;
        }

        return MediaSourceResolver.Resolve(new SongMedia
        {
            AudioPath = audioPath,
            InstrumentalPath = separateTracks ? song.InstrumentalPath : null,
            VocalsGain = vocalsGain,
            InstrumentalGain = instrumentalGain,
            VideoPath = song.VideoPath,
            YouTubeId = song.YouTubeId,
            BackgroundPath = song.BackgroundPath,
            CoverPath = song.CoverPath,
            VideoGapSec = song.VideoGapSec ?? 0,
            StartSec = song.StartSec,
            EndSec = song.EndMs is { } end ? end / 1000.0 : null,
        });
    }

    /// <summary>
    /// mpv's error in plain words. A local file that does not play is the song's problem; a YouTube failure only when
    /// the video itself is gone or blocked (<see cref="PlaybackError.SongProblem"/>).
    /// </summary>
    public static SongLoadException Explain(MediaException ex, MediaPlan? plan, string? ytDlpVersion)
    {
        PlaybackError e = PlaybackError.Explain(ex.Message);
        bool local = plan is not null && plan.Audio.Source is not MediaSource.YouTube;
        // An unexplained YouTube failure (e.g. still refused after the retries) is the typical outdated-yt-dlp case too.
        bool unexplainedYouTube = !local && plan is not null && e.Reason == PlaybackError.Explain("").Reason;
        return new SongLoadException(e.Reason, ReportDetails(e.Details, plan, ytDlpVersion), e.SongProblem || local, e.YtDlpMayHelp || unexplainedYouTube);
    }

    /// <summary>
    /// "Show details" / "Copy details": what a DJ pastes into a bug report — versions, system, the media and the time,
    /// then mpv's and yt-dlp's own words.
    /// </summary>
    private static string ReportDetails(string raw, MediaPlan? plan, string? ytDlpVersion)
        => $"""
            Ultrastar DJ {BuildInfo.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})
            yt-dlp {ytDlpVersion ?? "?"}
            Media: {plan?.Audio.Source.ToString() ?? "?"}
            Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}

            {raw}
            """;

    /// <summary>Thumbnail download must not hold up the load: pictures follow; ignored if another song came meanwhile.</summary>
    private async Task LoadPicturesAsync(Song song)
    {
        Bitmap? picture = await SongImages.PictureAsync(song, _thumbnails);
        Bitmap? backdrop = await SongImages.BackdropAsync(song, _thumbnails);
        if (ReferenceEquals(Song, song))
        {
            SetPictures(picture, backdrop);
        }
    }

    private void SetPictures(Bitmap? picture, Bitmap? backdrop)
    {
        Picture = picture;
        Backdrop = backdrop;
        PicturesChanged?.Invoke();
    }

    public async Task PreviewAsync()
    {
        if (CanPreview && await RewindIfFinishedAsync())
        {
            State = PlaybackState.Preview;
        }
    }

    /// <summary>Starts the countdown on every open beamer; the first one to finish starts the media. After Stop it replays from the start.</summary>
    public async Task PlayAsync()
    {
        if (CanPlay && await RewindIfFinishedAsync())
        {
            _countdownDone.Clear();
            State = PlaybackState.Countdown;
        }
    }

    /// <summary>Beamers back to their start view; the song stays loaded (rewound) and ready to play.</summary>
    public async Task HomeAsync()
    {
        if (CanHome && await RewindIfFinishedAsync())
        {
            State = PlaybackState.Loaded;
        }
    }

    /// <summary>
    /// After a song: back to its start. Stopped in the middle, the file is only paused and a seek does it. Played to
    /// the very end of its file, mpv has closed it (keep-open=no) and a seek fails — the song was replayed on an
    /// empty player and ended at once; it is loaded again instead. False if that failed (the DJ was told).
    /// </summary>
    private async Task<bool> RewindIfFinishedAsync()
    {
        if (State != PlaybackState.Score)
        {
            return true;
        }

        if (_media.Game.State is not (MediaState.Ended or MediaState.Idle) || Plan is not { } plan)
        {
            _media.Game.Seek(0);
            return true;
        }

        _log.LogInformation("Replay: the song's file ended — loading it again");
        IsBusy = true;
        try
        {
            await _media.Game.LoadAsync(plan);
            return true;
        }
        catch (MediaException ex)
        {
            SongLoadException explained = Explain(ex, plan, _ytDlp.CurrentVersion);
            _ytDlp.ShowError(L.T("playback.cannot_replay"), explained.Reasons, explained.YtDlpMayHelp, explained.Details);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Stopped during the 3-2-1: nothing was sung, so no scores — back to the loaded song (single-screen mode: the DJ
    /// view). The media has not started yet.
    /// </summary>
    public void CancelCountdown()
    {
        if (State == PlaybackState.Countdown)
        {
            _countdownDone.Clear();
            State = PlaybackState.Loaded;
        }
    }

    /// <summary>Called by each beamer when its 3-2-1 finishes. The first call starts the song; later ones are ignored.</summary>
    public void CountdownDone(DisplayId display)
    {
        if (State != PlaybackState.Countdown || !_countdownDone.Add(display) || _countdownDone.Count > 1)
        {
            return;
        }

        StartSong();
    }

    private void StartSong()
    {
        if (Song is null)
        {
            return;
        }

        // Who sings which voice (Core.Game.DuetVoices): solo everyone; a duet uses the DJ's assignments or the first
        // two set up; one player alone sings both voices.
        IReadOnlyList<(int PlayerId, int Voice)> singers = Singers();
        IReadOnlyList<PlayerConfig> active = [.. singers.Select(s => _players.Get(s.PlayerId))];
        Session = new GameSession(Song, singers.Select(s => new GamePlayer(s.PlayerId, s.Voice, MicDelayMs(_players.Get(s.PlayerId)))).ToList(), Difficulty) { Speed = Speed, Mode = Mode };
        _media.Game.Speed = Speed;
        // Media length in game time: when the video is the audio, its #VIDEOGAP intro is not part of the song.
        double? mediaLengthSec = _media.Game.Duration is { } d ? d.TotalSeconds - (Plan?.AudioOriginSec ?? 0) : null;
        Timeline = SongTimeline.For(Song, Session.LastBeat, TailWithoutKnownEndSec, mediaLengthSec);

        StartMics(active);
        BeginLowLatencyGc();
        _media.Game.Play();
        State = PlaybackState.Playing;
        StartTicker();
        _log.LogInformation("Song started: {Song} with players {Players}", Song.Title, string.Join(",", active.Select(p => p.Id)));
    }

    public void Pause()
    {
        if (CanPause)
        {
            _media.Game.Pause();
            State = PlaybackState.Paused;
        }
    }

    public void Resume()
    {
        if (CanResume)
        {
            _media.Game.Play();
            State = PlaybackState.Playing;
        }
    }

    private void StartMics(IReadOnlyList<PlayerConfig> active)
    {
        if (active.Count == 0)
        {
            return;
        }

        _audio.StartGameMics(active.Select(p => new MicSlot(p.Id, p.Mic!, p.InputGain, p.Threshold)).ToList());
        string? monitorOut = _outputs.GamePortAudioDeviceId();
        if (monitorOut is not null)
        {
            _audio.StartMonitor(monitorOut, _media.Game.ChannelOffset);
        }
    }

    // ── GC during a song ────────────────────────────────────────────────
    // Our PortAudio callbacks (mic monitor) are managed code on CoreAudio's IO thread, shared with mpv's output to the
    // same device: a GC pause stalls both → crackling. SustainedLowLatency avoids blocking full collections while the
    // song runs; the counts logged at the end show how quiet the song really was.
    private GCLatencyMode? _gcModeBefore;
    private (int Gen0, int Gen1, int Gen2, long Bytes) _gcAtStart;

    private void BeginLowLatencyGc()
    {
        _gcModeBefore ??= GCSettings.LatencyMode;
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        _gcAtStart = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalAllocatedBytes());
    }

    private void EndLowLatencyGc()
    {
        if (_gcModeBefore is not { } before)
        {
            return;
        }

        GCSettings.LatencyMode = before;
        _gcModeBefore = null;
        _log.LogInformation("GC during the song: gen0 {Gen0}, gen1 {Gen1}, gen2 {Gen2}, {Mb:F1} MB allocated",
            GC.CollectionCount(0) - _gcAtStart.Gen0, GC.CollectionCount(1) - _gcAtStart.Gen1, GC.CollectionCount(2) - _gcAtStart.Gen2,
            (GC.GetTotalAllocatedBytes() - _gcAtStart.Bytes) / 1048576.0);
    }

    /// <summary>
    /// A beamer closed while a song runs (by hand, from the Displays panel, or a failure): its singers can no longer
    /// see the notes, so the song stops like with Stop (score screen, song stays loaded).
    /// </summary>
    private void OnDisplayOpenStateChanged(DisplayId id, bool isOpen)
    {
        if (isOpen || !CanStop)
        {
            return;
        }

        Stop();
        _notifications.Warn(L.F("playback.display_closed", (int)id), L.T("playback.display_closed_detail"));
    }

    /// <summary>
    /// A display's screen was unplugged. With singers on it the song stops and rewinds (they no longer see their
    /// notes); without, it plays on. The display stays open, parked next to the DJ window until the screen is back.
    /// </summary>
    private void OnDisplayScreenLost(DisplayId id, string screen)
    {
        string title = L.F("playback.screen_lost", (int)id, screen);
        if (CanStop && _displays.PlayersOn(id).Count > 0)
        {
            Stop();
            _ = HomeAsync();
            _notifications.Warn(L.F("playback.screen_lost_stopped", title), L.T("playback.screen_lost_stopped_detail"));
            return;
        }

        _notifications.Warn(title, L.T("playback.screen_lost_detail"));
    }

    /// <summary>
    /// The game output was unplugged mid-song: stop and rewind (as when a mic is lost). Playing on from the default
    /// speakers would be out of sync — the latency belongs to the unplugged output. The displays stay open.
    /// </summary>
    private void OnGameOutputLost(string name)
    {
        if (State is not (PlaybackState.Countdown or PlaybackState.Playing or PlaybackState.Paused))
        {
            return;
        }

        Stop();
        _ = HomeAsync();
        _notifications.Warn(L.T("playback.output_lost"), L.F("playback.output_lost_detail", name));
    }

    /// <summary>
    /// A singer's mic died mid-song: stop the song (rewound, still loaded) and close the beamers — the setup has
    /// changed, the DJ sets it up again. The mic is unassigned by <see cref="AudioInputService"/> right after.
    /// </summary>
    private void OnGameMicLost(IReadOnlyList<PlayerConfig> players)
    {
        if (State is not (PlaybackState.Playing or PlaybackState.Paused))
        {
            return;
        }

        Stop();
        // Stopped mid-song: the file is only paused, so this rewinds at once (no reload, nothing to await).
        _ = HomeAsync();
        foreach (DisplayId id in (ReadOnlySpan<DisplayId>)[DisplayId.Beamer1, DisplayId.Beamer2])
        {
            _displays.Close(id);
        }

        string who = players.Count > 0 ? string.Join(", ", players.Select(MicPresence.Describe)) : L.T("playback.a_mic");
        _notifications.Warn(
            L.T("playback.mic_lost"),
            L.F("playback.mic_lost_detail", who));
    }

    /// <summary>Ends the song: media paused, mics off, score screen. The song stays loaded.</summary>
    public void Stop()
    {
        if (!CanStop)
        {
            return;
        }

        StopTicker();
        _audio.StopAll();
        _media.Game.Pause();
        EndLowLatencyGc();
        State = PlaybackState.Score;
    }

    private async Task ClearCoreAsync()
    {
        StopTicker();
        _audio.StopAll();
        EndLowLatencyGc();
        await _media.Game.UnloadAsync();
        Song = null;
        SetPictures(null, null);
        Plan = null;
        Session = null;
        State = PlaybackState.Idle;
    }

    // ── 60 Hz game tick ─────────────────────────────────────────────────

    private void StartTicker()
    {
        StopTicker();
        _tickCts = new CancellationTokenSource();
        CancellationToken ct = _tickCts.Token;
        _tickLoop = Task.Run(() => TickLoopAsync(ct), ct);
    }

    private void StopTicker()
    {
        _tickCts?.Cancel();
        _tickCts?.Dispose();
        _tickCts = null;
        _tickLoop = null;
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TickPeriod);
        DateTime lastSpeedRoundUpdate = DateTime.MinValue;
        // Same end as the beamers' remaining time (#END or the media's length).
        double stopAfterSec = Timeline?.EndSec ?? double.MaxValue;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                IGameClock? clock = Clock;
                GameSession? session = Session;
                if (clock is null || session is null)
                {
                    continue;
                }

                double pos = LatencyModel.DisplaySec(clock.PositionSec, _outputs.GameLatencyMs, Speed);
                Ticked?.Invoke(new GameTickInfo(pos, session.BeatAt(pos)));

                if (State == PlaybackState.Playing)
                {
                    if (Mode == PlaybackMode.SpeedRound && Timeline is { LengthSec: > 0 } timeline
                        && DateTime.UtcNow - lastSpeedRoundUpdate >= SpeedRoundUpdatePeriod)
                    {
                        lastSpeedRoundUpdate = DateTime.UtcNow;
                        double targetSpeed = SpeedRoundAt(timeline.Fraction(pos));
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (State == PlaybackState.Playing && Mode == PlaybackMode.SpeedRound)
                            {
                                SetSpeed(targetSpeed);
                            }
                        });
                    }

                    IReadOnlyList<PitchTick> ticks = session.Tick(pos, id => _audio.Mics.Pipeline(id)?.LastMidiNote ?? -1);
                    PitchTicked?.Invoke(ticks);

                    if (pos >= stopAfterSec)
                    {
                        Dispatcher.UIThread.Post(Stop);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Three sawtooth ramps across the song: each rises from 1× to 2×, then returns to 1×.</summary>
    private static double SpeedRoundAt(double songFraction)
    {
        double progress = Math.Clamp(songFraction, 0, 1);
        double phase = (progress * SpeedRoundCycles) % 1.0;
        return 1.0 + (SpeedRoundMax - 1.0) * phase;
    }

    /// <summary>
    /// How loud the player sings right now, 0..1 above their noise gate (<see cref="MicActivity"/>) — the beamer's
    /// mic meter. Render thread: two volatile reads, no allocation.
    /// </summary>
    public double MicActivityOf(int playerId)
        => _audio.Mics.Pipeline(playerId) is { } p ? MicActivity.Level(p.LevelRms, p.Threshold) : 0;

    /// <summary>The player's scoring delay on the game output now: its calibration there, or an estimate.</summary>
    public double MicDelayMs(PlayerConfig p) => _outputs.MicDelayFor(p).Ms;

    public void Dispose() => StopTicker();
}

/// <summary>A song cannot be loaded. <see cref="Exception.Message"/>: plain reasons, one per line; <see cref="Details"/>: raw cause.</summary>
/// <param name="message">Plain reasons, one per line.</param>
/// <param name="details">Raw cause for "Show details".</param>
/// <param name="songProblem">The song itself is the problem (broken file, no YouTube link, video removed): the
/// library marks it (<see cref="LoadFailureService"/>). False for connection trouble.</param>
/// <param name="ytDlpMayHelp">A newer yt-dlp would likely fix it (YouTube refused or blocked the stream).</param>
public sealed class SongLoadException(string message, string? details = null, bool songProblem = false, bool ytDlpMayHelp = false) : Exception(message)
{
    public string? Details { get; } = details;
    public bool SongProblem { get; } = songProblem;
    /// <summary>The dialog then points to Settings → YouTube (YtDlpService.WithHint).</summary>
    public bool YtDlpMayHelp { get; } = ytDlpMayHelp;

    public IReadOnlyList<string> Reasons => Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
