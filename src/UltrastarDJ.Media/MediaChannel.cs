using Microsoft.Extensions.Logging;
using UltrastarDJ.Core.Playback;

namespace UltrastarDJ.Media;

public enum MediaChannelKind
{
    Game,
    Preview,
}

/// <summary>
/// One output path (game speakers or DJ headphones). Owns the players for the current song, the
/// output device, gain, metering, a <see cref="FrameBus"/> for its video and the <see cref="IGameClock"/>.
/// Long-lived; players are recreated per load.
/// </summary>
public sealed class MediaChannel : IAsyncDisposable
{
    private readonly IMediaPlayerFactory _factory;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IMediaPlayer? _audio;
    private IMediaPlayer? _secondaryAudio;
    private IMediaPlayer? _visual;
    // Asked for the device list while no song is loaded; kept, not rebuilt per call (it was every 3 s — a whole mpv
    // start and stop each time, minutes of stalls on slow PCs). mpv's hot-plug keeps its list current.
    private IMediaPlayer? _probe;
    private readonly Lock _probeLock = new();
    private ClockFollower? _follower;
    private ClockFollower? _secondaryFollower;
    private MediaGameClock? _clock;
    private AudioTrackKind _audioTrack;
    private AudioTrackKind? _secondaryAudioTrack;
    private double _vocalsGain = 1;
    private double _instrumentalGain;
    private string _deviceId = AudioOutputDevice.Auto.Id;
    private double _gain = 1.0;
    private bool _disposed;

    public MediaChannel(MediaChannelKind kind, IMediaPlayerFactory factory, ILoggerFactory loggers)
    {
        Kind = kind;
        _factory = factory;
        _loggers = loggers;
        _log = loggers.CreateLogger($"UltrastarDJ.Media.MediaChannel.{kind}");
    }

    public MediaChannelKind Kind { get; }

    /// <summary>Video of the current song (from whichever player carries it). Surfaces subscribe once.</summary>
    public FrameBus Frames { get; } = new();

    public MediaPlan? Plan { get; private set; }

    /// <summary>Game time; valid after a successful <see cref="LoadAsync"/>.</summary>
    public IGameClock? Clock => _clock;

    public MediaState State => _audio?.State ?? MediaState.Idle;
    public TimeSpan Position => _audio?.Position ?? TimeSpan.Zero;
    public TimeSpan? Duration => _audio?.Duration;

    /// <summary>Playback speed of the loaded song (mpv keeps the pitch); the clock and any following visual go along.</summary>
    public double Speed
    {
        get => _audio?.Speed ?? 1.0;
        set
        {
            if (_audio is not null)
            {
                _audio.Speed = value;
            }
        }
    }
    public double LevelRms => _audio?.LevelRms ?? 0;
    public bool HasSeparateTrackMix => _secondaryAudio is not null;
    public double VocalsGain
    {
        get => _vocalsGain;
        set { _vocalsGain = Math.Clamp(value, 0, 1); ApplyTrackVolumes(); }
    }
    public double InstrumentalGain
    {
        get => _instrumentalGain;
        set { _instrumentalGain = Math.Clamp(value, 0, 1); ApplyTrackVolumes(); }
    }
    public double VisualDriftSec => _follower?.LastDriftSec ?? 0;

    public event Action<MediaState>? StateChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? EndReached;

    /// <summary>mpv audio device id. Applied immediately to the current audio player and to future ones.</summary>
    public string DeviceId
    {
        get => _deviceId;
        set
        {
            _deviceId = string.IsNullOrEmpty(value) ? AudioOutputDevice.Auto.Id : value;
            if (_audio is not null)
            {
                _audio.AudioDevice = _deviceId;
            }
            if (_secondaryAudio is not null)
            {
                _secondaryAudio.AudioDevice = _deviceId;
            }

            _log.LogInformation("{Channel}: output device → {Device}", Kind, _deviceId);
        }
    }

    /// <summary>First channel of the stereo pair on a multichannel device (0 = ch 1–2, 2 = ch 3–4 …).</summary>
    public int ChannelOffset { get; private set; }

    /// <summary>Total channels the device exposes (from the audio backend); 2 for ordinary stereo outputs.</summary>
    public int DeviceChannels { get; private set; } = 2;

    public void SetRouting(string deviceId, int deviceChannels, int channelOffset)
    {
        DeviceChannels = Math.Max(2, deviceChannels);
        ChannelOffset = Math.Clamp(channelOffset, 0, DeviceChannels - 2);
        DeviceId = deviceId;
        _audio?.SetChannelRouting(DeviceChannels, ChannelOffset);
        _secondaryAudio?.SetChannelRouting(DeviceChannels, ChannelOffset);
    }

    /// <summary>0..1 linear gain.</summary>
    public double Gain
    {
        get => _gain;
        set
        {
            _gain = Math.Clamp(value, 0, 1);
            ApplyTrackVolumes();
        }
    }

    public Task<IReadOnlyList<AudioOutputDevice>> ListAudioDevicesAsync()
    {
        // Always the idle player kept for this, never the song's: that one is destroyed on the UI thread whenever a
        // song is cleared (stopped, its speaker gone), and the 3-second device check asking it at that moment read
        // freed memory — the app crashed when a Bluetooth speaker switched itself off.
        IMediaPlayer probe;
        lock (_probeLock)
        {
            probe = _probe ??= _factory.Create($"{Kind}-probe", video: false);
        }

        return Task.FromResult(probe.ListAudioDevices());
    }

    /// <summary>Loads a plan. Returns when every role is <see cref="MediaState.Ready"/>.</summary>
    public async Task LoadAsync(MediaPlan plan, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await UnloadCoreAsync().ConfigureAwait(false);
            Plan = plan;
            _log.LogInformation("{Channel}: case {Case} — audio {Audio}{Visual}", Kind, plan.Case, plan.Audio.Source,
                plan.Visual is null ? "" : $", visual {plan.Visual.Source}");

            _audio = _factory.Create($"{Kind}-audio", video: plan.AudioRoleHasVideo);
            _audio.AudioDevice = _deviceId;
            _audio.SetChannelRouting(DeviceChannels, ChannelOffset);
            _audioTrack = plan.AudioTrack;
            _secondaryAudioTrack = plan.SecondaryAudioTrack;
            _vocalsGain = plan.VocalsGain;
            _instrumentalGain = plan.InstrumentalGain;
            _audio.Volume = _gain * (plan.SecondaryAudio is null ? 1 : MpvVolumeForLinearMix(TrackGain(_audioTrack)));
            _audio.StateChanged += s => StateChanged?.Invoke(s);
            _audio.ErrorOccurred += e => ErrorOccurred?.Invoke(e);
            _audio.EndReached += () => EndReached?.Invoke();
            _clock = new MediaGameClock(_audio, plan.AudioOriginSec);

            Task audioLoad = _audio.LoadAsync(plan.Audio.Source, plan.Audio.Options, ct);
            Task visualLoad = Task.CompletedTask;
            Task secondaryLoad = Task.CompletedTask;

            if (plan.SecondaryAudio is { } second && plan.SecondaryAudioTrack is { } secondTrack)
            {
                _secondaryAudio = _factory.Create($"{Kind}-audio-secondary", video: false);
                _secondaryAudio.AudioDevice = _deviceId;
                _secondaryAudio.SetChannelRouting(DeviceChannels, ChannelOffset);
                _secondaryAudio.Volume = _gain * MpvVolumeForLinearMix(TrackGain(secondTrack));
                secondaryLoad = _secondaryAudio.LoadAsync(second.Source, second.Options, ct);
            }

            if (plan.Visual is not null)
            {
                _visual = _factory.Create($"{Kind}-visual", video: true);
                _visual.Muted = true;
                _visual.ErrorOccurred += e => _log.LogWarning("{Channel}: visual failed, continuing without video: {Error}", Kind, e);
                visualLoad = _visual.LoadAsync(plan.Visual.Source, plan.Visual.Options, ct);
            }

            await audioLoad.ConfigureAwait(false);
            if (_secondaryAudio is not null)
            {
                try
                {
                    await secondaryLoad.ConfigureAwait(false);
                    _secondaryFollower = new ClockFollower(_secondaryAudio, _clock!, 0, _loggers.CreateLogger<ClockFollower>());
                }
                catch (MediaException ex)
                {
                    _log.LogWarning("{Channel}: secondary audio failed, continuing with the selected track only: {Error}", Kind, ex.Message);
                    await DisposeSecondaryAudioAsync().ConfigureAwait(false);
                    _secondaryAudioTrack = null;
                    _audio.Volume = _gain;
                }
            }
            try
            {
                await visualLoad.ConfigureAwait(false);
            }
            catch (MediaException)
            {
                // Visual is optional: a blocked YouTube background must not stop the song.
                await DisposeVisualAsync().ConfigureAwait(false);
            }

            Frames.SetSource(plan.AudioRoleHasVideo ? _audio.Frames : _visual?.Frames);

            if (_visual is not null)
            {
                _follower = new ClockFollower(_visual, _clock, plan.VideoGapSec, _loggers.CreateLogger<ClockFollower>());
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Play() => _audio?.Play();
    public void Pause() => _audio?.Pause();

    /// <summary>Seek in game time.</summary>
    public void Seek(double gameTimeSec)
    {
        if (_audio is null || Plan is null)
        {
            return;
        }

        _audio.Seek(TimeSpan.FromSeconds(gameTimeSec + Plan.AudioOriginSec));
        _visual?.Seek(TimeSpan.FromSeconds(gameTimeSec + Plan.VideoGapSec));
    }

    public async Task UnloadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await UnloadCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UnloadCoreAsync()
    {
        Frames.SetSource(null);
        if (_follower is not null)
        {
            await _follower.DisposeAsync().ConfigureAwait(false);
            _follower = null;
        }

        await DisposeSecondaryAudioAsync().ConfigureAwait(false);
        await DisposeVisualAsync().ConfigureAwait(false);
        if (_audio is not null)
        {
            await _audio.DisposeAsync().ConfigureAwait(false);
            _audio = null;
        }

        _clock = null;
        Plan = null;
    }

    private async Task DisposeVisualAsync()
    {
        if (_visual is not null)
        {
            await _visual.DisposeAsync().ConfigureAwait(false);
            _visual = null;
        }
    }

    private double TrackGain(AudioTrackKind track) => track == AudioTrackKind.Vocals ? _vocalsGain : _instrumentalGain;

    // mpv's software-volume curve is cubic. Invert it so these two DJ controls scale mix amplitude linearly.
    private static double MpvVolumeForLinearMix(double gain) => Math.Cbrt(Math.Clamp(gain, 0, 1));

    private void ApplyTrackVolumes()
    {
        if (_audio is not null)
        {
            _audio.Volume = _gain * (HasSeparateTrackMix ? MpvVolumeForLinearMix(TrackGain(_audioTrack)) : 1);
        }

        if (_secondaryAudio is not null && _secondaryAudioTrack is { } secondTrack)
        {
            _secondaryAudio.Volume = _gain * MpvVolumeForLinearMix(TrackGain(secondTrack));
        }
    }

    private async Task DisposeSecondaryAudioAsync()
    {
        if (_secondaryFollower is not null)
        {
            await _secondaryFollower.DisposeAsync().ConfigureAwait(false);
            _secondaryFollower = null;
        }

        if (_secondaryAudio is not null)
        {
            await _secondaryAudio.DisposeAsync().ConfigureAwait(false);
            _secondaryAudio = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await UnloadAsync().ConfigureAwait(false);
        if (_probe is not null)
        {
            await _probe.DisposeAsync().ConfigureAwait(false);
        }

        Frames.Dispose();
        _gate.Dispose();
    }
}
