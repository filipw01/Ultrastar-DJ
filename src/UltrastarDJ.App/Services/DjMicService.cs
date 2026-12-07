using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using UltrastarDJ.App.Localization;
using UltrastarDJ.Audio;
using UltrastarDJ.Audio.Mics;
using UltrastarDJ.Audio.Monitor;
using UltrastarDJ.Core.Abstractions;
using UltrastarDJ.Core.Playback;
using UltrastarDJ.Core.Players;

namespace UltrastarDJ.App.Services;

/// <summary>
/// The DJ mic (docs/03-game-engine.md "DJ mic"): one input heard on the game output while no song runs, for
/// announcements. Its own <see cref="MicEngine"/> and <see cref="MonitorMixer"/>, so it never touches the singers'
/// streams. Open only while on: an open stream stops the plug/unplug poll. Always starts off; a song (countdown on)
/// switches it off and it stays off.
/// </summary>
public sealed class DjMicService : IDisposable
{
    private const string SettingsName = "dj-mic";
    private const int Slot = 0; // player ids are 1–4

    private readonly ISettingsStore _settings;
    private readonly OutputsService _outputs;
    private readonly MediaService _media;
    private readonly PlaybackService _playback;
    private readonly NotificationService _notifications;
    private readonly ILogger<DjMicService> _log;
    private readonly MicEngine _engine;
    private readonly MonitorMixer _mixer;
    private bool _offRequested;

    public DjMicService(ISettingsStore settings, IAudioBackend backend, OutputsService outputs, MediaService media, PlaybackService playback,
        NotificationService notifications, ILoggerFactory loggers)
    {
        _settings = settings;
        _outputs = outputs;
        _media = media;
        _playback = playback;
        _notifications = notifications;
        _log = loggers.CreateLogger<DjMicService>();
        _engine = new MicEngine(backend, loggers.CreateLogger<MicEngine>());
        _mixer = new MonitorMixer(backend, loggers.CreateLogger<MonitorMixer>());
        Config = settings.Load(SettingsName, new DjMicConfig());
        _engine.DeviceLost += id => Dispatcher.UIThread.Post(() => OnDeviceLost(id));
        _playback.StateChanged += _ => OnPlaybackChanged();
        _outputs.GameOutputChanged += () => TurnOff();
    }

    /// <summary>UI thread: on/off, connecting, allowed or config changed.</summary>
    public event Action? Changed;

    public DjMicConfig Config { get; private set; }

    public bool IsOn { get; private set; }

    /// <summary>Opening (can take seconds when the device is slow to answer).</summary>
    public bool IsConnecting { get; private set; }

    /// <summary>A mic is chosen and no song runs.</summary>
    public bool CanTurnOn => Config.Mic is not null && PlaybackRules.DjMicAllowed(_playback.State);

    /// <summary>The mic after gain (pre-gate), 0..1, while on.</summary>
    public double Level => IsOn ? _engine.Pipeline(Slot)?.LevelRms ?? 0 : 0;

    public bool IsGated => IsOn && (_engine.Pipeline(Slot)?.IsGated ?? false);

    public void Update(Func<DjMicConfig, DjMicConfig> change)
    {
        DjMicConfig before = Config;
        Config = change(Config);
        _settings.Save(SettingsName, Config);
        if (_engine.Pipeline(Slot) is { } pipe)
        {
            pipe.InputGain = Config.InputGain;
            pipe.Threshold = Config.Threshold;
        }

        _mixer.SetGain(Slot, Config.Volume);
        if (IsOn)
        {
            _mixer.OpenIfAudible();
        }

        if (!Equals(before.Mic, Config.Mic))
        {
            TurnOff();
        }

        Changed?.Invoke();
    }

    public async Task ToggleAsync()
    {
        if (IsOn || IsConnecting)
        {
            TurnOff();
        }
        else
        {
            await TurnOnAsync();
        }
    }

    private async Task TurnOnAsync()
    {
        if (!CanTurnOn || Config.Mic is not { } mic)
        {
            return;
        }

        if (_outputs.GamePortAudioDeviceId() is not { } output)
        {
            _notifications.Warn(L.T("dj_mic.title"), L.T("audio_input.output_missing"));
            return;
        }

        IsConnecting = true;
        _offRequested = false;
        Changed?.Invoke();
        DjMicConfig config = Config;
        int channelOffset = _media.Game.ChannelOffset;
        // Off the UI thread: a device that does not answer holds the open for seconds (DeviceWatchdog).
        (bool micOpen, bool notResponding, bool mixerOpen) = await Task.Run(() =>
        {
            _engine.Start([new MicSlot(Slot, mic, config.InputGain, config.Threshold)]);
            if (!_engine.IsRunning)
            {
                return (false, _engine.NotResponding.Count > 0, false);
            }

            _mixer.Start(output, channelOffset, _engine.Pipelines);
            _mixer.SetGain(Slot, config.Volume);
            _mixer.OpenIfAudible();
            return (true, false, _mixer.IsRunning);
        });

        IsConnecting = false;
        if (micOpen && mixerOpen && !_offRequested && CanTurnOn)
        {
            IsOn = true;
            _log.LogInformation("DJ mic on: {Device} ({Channel})", mic.DeviceId, mic.Channel);
        }
        else
        {
            CloseStreams();
            if (notResponding)
            {
                _notifications.Warn(L.T("mic.not_responding"), L.F("mic.not_responding_detail", $"{L.T("dj_mic.title")} ({mic.DeviceId})"));
            }
            else if (!micOpen)
            {
                _notifications.Warn(L.T("dj_mic.title"), L.T("audio_input.cannot_open_mic"));
            }
            else if (!mixerOpen)
            {
                _notifications.Warn(L.T("dj_mic.title"), L.T("audio_input.cannot_open_monitor"));
            }
        }

        Changed?.Invoke();
    }

    public void TurnOff()
    {
        if (IsConnecting)
        {
            // The open finishes on its own and closes again.
            _offRequested = true;
            return;
        }

        if (!IsOn)
        {
            return;
        }

        IsOn = false;
        CloseStreams();
        _log.LogInformation("DJ mic off");
        Changed?.Invoke();
    }

    private void CloseStreams()
    {
        _mixer.Stop();
        _engine.Stop();
    }

    private void OnPlaybackChanged()
    {
        if (!PlaybackRules.DjMicAllowed(_playback.State))
        {
            TurnOff();
        }

        Changed?.Invoke();
    }

    private void OnDeviceLost(string deviceId)
    {
        TurnOff();
        _notifications.Warn(L.T("mic.disconnected"), $"{L.T("dj_mic.title")} ({deviceId})");
    }

    public void Dispose()
    {
        CloseStreams();
        _engine.Dispose();
        _mixer.Dispose();
    }
}
