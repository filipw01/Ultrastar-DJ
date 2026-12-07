using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using UltrastarDJ.App.Services;
using UltrastarDJ.Core.Playback;
using UltrastarDJ.Core.Songs;
using UltrastarDJ.Infrastructure.Library;
using UltrastarDJ.Media;
using UltrastarDJ.App.Localization;

namespace UltrastarDJ.App.ViewModels;

/// <summary>
/// Preview player (DJ headphones). Plays on the preview channel with its own output device and fader;
/// hands songs on to the queue or the game.
/// </summary>
public sealed partial class PreviewViewModel : ViewModelBase, IDisposable
{
    private readonly MediaService _media;
    private readonly OutputsService _outputs;
    private readonly ThumbnailService _thumbnails;
    private readonly LoadFailureService _failures;
    private readonly YtDlpService _ytDlp;
    private readonly SongResolver _resolver;
    private readonly QueueViewModel _queue;
    private readonly NowPlayingViewModel _nowPlaying;
    private readonly NotificationService _notifications;
    private readonly ILogger<PreviewViewModel> _log;
    private readonly DispatcherTimer _poll;
    private bool _polling;

    [ObservableProperty] private Song? _song;
    [ObservableProperty] private Bitmap? _cover;
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _loading;
    [ObservableProperty] private double _fraction;
    [ObservableProperty] private string _elapsed = "0:00";
    [ObservableProperty] private string _remaining = "0:00";
    /// <summary>A song with a known length is loaded: the time pills and the seek line show.</summary>
    [ObservableProperty] private bool _hasTimes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeterLevel))] private double _gain;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MeterLevel))] private double _level;

    /// <summary>What the fader lets through: mpv meters before its (cubic) volume, the meter shows after it.</summary>
    public double MeterLevel => Level * VolumeCurve.MpvAmplitude(Gain);

    public PreviewViewModel(MediaService media, OutputsService outputs, SongResolver resolver, QueueViewModel queue, NowPlayingViewModel nowPlaying,
        NotificationService notifications, ThumbnailService thumbnails, LoadFailureService failures, YtDlpService ytDlp, DjMicViewModel djMic, ILogger<PreviewViewModel> log)
    {
        DjMic = djMic;
        _ytDlp = ytDlp;
        _failures = failures;
        _thumbnails = thumbnails;
        _media = media;
        _outputs = outputs;
        _resolver = resolver;
        _queue = queue;
        _nowPlaying = nowPlaying;
        _nowPlaying.LoadAvailabilityChanged += () =>
        {
            LoadIntoGameCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(LoadSongTip));
        };
        _notifications = notifications;
        _log = log;
        _gain = outputs.Preview.Gain;
        outputs.Changed += () => { _polling = true; Gain = outputs.Preview.Gain; _polling = false; };
        media.Preview.Frames.SourceChanged += () => Dispatcher.UIThread.Post(() => HasVideo = media.Preview.Frames.HasSource);
        _poll = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Poll());
        _poll.Start();
    }

    public FrameBus Frames => _media.Preview.Frames;

    /// <summary>The DJ mic row under the preview fader.</summary>
    public DjMicViewModel DjMic { get; }
    public bool HasSong => Song is not null;
    /// <summary>The still picture lies under the video, which stays transparent until its first frame.</summary>
    public bool ShowCover => HasSong && Cover is not null;
    partial void OnCoverChanged(Bitmap? value) => OnPropertyChanged(nameof(ShowCover));
    public string Title => Song?.Title ?? L.T("game_player.no_song");
    public string Artist => Song?.Artist ?? L.T("preview.double_click");

    partial void OnSongChanged(Song? value)
    {
        OnPropertyChanged(nameof(HasSong));
        OnPropertyChanged(nameof(ShowCover));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Artist));
        AddToQueueCommand.NotifyCanExecuteChanged();
        LoadIntoGameCommand.NotifyCanExecuteChanged();
    }

    partial void OnHasVideoChanged(bool value) => OnPropertyChanged(nameof(ShowCover));

    partial void OnGainChanged(double value)
    {
        if (!_polling)
        {
            _outputs.SetPreviewGain(value);
        }
    }

    /// <summary>User clicked or dragged the seek line.</summary>
    partial void OnFractionChanged(double value)
    {
        if (!_polling && _media.Preview.Duration is { } d && d.TotalSeconds > 0)
        {
            _media.Preview.Seek(value * d.TotalSeconds - (_media.Preview.Plan?.AudioOriginSec ?? 0));
        }
    }

    /// <summary>A new song while one is still loading takes over: the first is cancelled, so nothing stays stuck.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task LoadAsync(Song? song)
    {
        if (song is null)
        {
            return;
        }

        _loadCts?.Cancel();
        using CancellationTokenSource cts = new();
        _loadCts = cts;
        CancellationToken ct = cts.Token;
        Loading = true;
        MediaPlan? plan = null;
        try
        {
            Song resolved = await _resolver.ResolveAsync(song, ct);
            Song = resolved;
            Cover = null;
            _ = ShowPictureAsync(resolved);
            plan = MediaSourceResolver.Resolve(new SongMedia
            {
                AudioPath = resolved.AudioPath,
                VideoPath = resolved.VideoPath,
                YouTubeId = resolved.YouTubeId,
                BackgroundPath = resolved.BackgroundPath,
                CoverPath = resolved.CoverPath,
                VideoGapSec = resolved.VideoGapSec ?? 0,
            }, maxHeight: 360);
            await _media.Preview.LoadAsync(plan, ct);
            _media.Preview.Play();
            _failures.Loaded(song);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // ✕ or another song: this one is dropped; with nothing after it the player is empty again.
            if (ReferenceEquals(_loadCts, cts))
            {
                await _media.Preview.UnloadAsync();
                Song = null;
                Cover = null;
            }
        }
        catch (SongLoadException ex)
        {
            if (ex.SongProblem)
            {
                _failures.Failed(song, ex.Reasons[0]);
            }

            _ytDlp.ShowError(L.T("preview.cannot_preview"), ex.Reasons, ex.YtDlpMayHelp, ex.Details);
        }
        catch (MediaException ex)
        {
            _log.LogWarning("Preview failed: {Error}", ex.Message);
            SongLoadException explained = PlaybackService.Explain(ex, plan, _ytDlp.CurrentVersion);
            if (explained.SongProblem)
            {
                _failures.Failed(song, explained.Reasons[0]);
            }

            _ytDlp.ShowError(L.T("preview.cannot_preview"), explained.Reasons, explained.YtDlpMayHelp, explained.Details);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                Loading = false;
            }
        }
    }

    private CancellationTokenSource? _loadCts;

    /// <summary>The ✕ on the spinner: the song stops loading.</summary>
    [RelayCommand]
    private void CancelLoad() => _loadCts?.Cancel();

    /// <summary>Thumbnail / cover in parallel with loading the media; ignored if another song came meanwhile.</summary>
    private async Task ShowPictureAsync(Song song)
    {
        Bitmap? picture = await SongImages.PictureAsync(song, _thumbnails);
        if (ReferenceEquals(Song, song))
        {
            Cover = picture;
        }
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (_media.Preview.State == MediaState.Playing)
        {
            _media.Preview.Pause();
        }
        else
        {
            _media.Preview.Play();
        }
    }

    [RelayCommand(CanExecute = nameof(HasSong))]
    private void AddToQueue() => _queue.Add(Song!);

    [RelayCommand(CanExecute = nameof(CanLoadIntoGame), AllowConcurrentExecutions = true)]
    private Task LoadIntoGameAsync() => _nowPlaying.LoadCommand.ExecuteAsync(Song);

    private bool CanLoadIntoGame() => HasSong && _nowPlaying.CanLoadSong;

    public string LoadSongTip => _nowPlaying.LoadSongTip;

    private void Poll()
    {
        MediaChannel ch = _media.Preview;
        IsPlaying = ch.State == MediaState.Playing;
        Level = ch.LevelRms;
        _polling = true;
        double pos = ch.Clock?.PositionSec ?? 0;
        double dur = ch.Duration?.TotalSeconds ?? 0;
        Fraction = dur > 0 ? Math.Clamp(pos / dur, 0, 1) : 0;
        HasTimes = HasSong && dur > 0;
        Elapsed = Fmt(Math.Clamp(pos, 0, dur));
        Remaining = Fmt(Math.Max(0, dur - pos));
        _polling = false;
    }

    private static string Fmt(double s) => $"{(int)s / 60}:{(int)s % 60:00}";

    public void Dispose() => _poll.Stop();
}
