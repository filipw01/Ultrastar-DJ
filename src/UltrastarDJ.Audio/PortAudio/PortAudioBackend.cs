using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PortAudioSharp;
using PaNativeStream = PortAudioSharp.Stream;
using UltrastarDJ.Core.Localization;

namespace UltrastarDJ.Audio.PortAudio;

/// <summary>
/// <see cref="IAudioBackend"/> over PortAudio. Holds Pa_Initialize for its lifetime; device refresh
/// re-initialises, which is why it is refused while streams exist. Refresh runs on a background poll, so opening a
/// stream takes the same lock: a re-initialise can never happen between resolving a device index and opening it.
/// Starting and stopping a stream run outside that lock and under a <see cref="DeviceWatchdog"/>: the driver can block
/// there for good (docs/03-game-engine.md "Mic plug / unplug"), and that must cost only that device.
/// </summary>
public sealed class PortAudioBackend : IAudioBackend
{
    private static readonly Lock InitLock = new();

    /// <summary>
    /// Block size for output streams. On macOS PortAudio sets the device's IO buffer from the stream's latency, and that
    /// buffer is per process: asking for the lowest latency shrank the MacBook speakers' buffer to its minimum, so mpv's
    /// song output in this process (same device) crackled while the mic monitor was open. 512 frames is CoreAudio's own
    /// default (~11 ms at 48 kHz) — the monitor stays responsive and mpv keeps the buffer it expects.
    /// </summary>
    public const uint OutputBlockFrames = 512;

    // A normal start takes milliseconds, a Bluetooth device about a second; stop is quicker still.
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private readonly ILogger<PortAudioBackend> _log;
    private readonly DeviceWatchdog _watchdog;
    private readonly HashSet<PaStream> _streams = [];
    private List<AudioDeviceInfo> _devices = [];
    private Dictionary<string, int> _indexById = [];
    private bool _initialised;

    public PortAudioBackend(ILogger<PortAudioBackend> log)
    {
        _log = log;
        _watchdog = new DeviceWatchdog(StartTimeout, StopTimeout, log);
        Initialise();
        _log.LogInformation("PortAudio {Version}: {Count} devices", PortAudioSharp.PortAudio.VersionInfo.versionText, _devices.Count);
    }

    public IReadOnlyList<AudioDeviceInfo> Devices => _devices;

    public AudioDeviceInfo? Find(string deviceId)
        => _devices.FirstOrDefault(d => d.Id == deviceId) ?? (IsSinkPcm(deviceId) && PluginOf(deviceId) is { } plugin
            ? new AudioDeviceInfo(deviceId, deviceId, 0, 2, plugin.DefaultSampleRateHz, false, false)
            : null);

    public string? SinkOutputId(string sinkName) => OperatingSystem.IsLinux() ? SinkPcm(sinkName, _devices.Select(d => d.Name)) : null;

    // ── Linux: sound-server sinks ──
    // PortAudio here talks to ALSA only, where PipeWire / PulseAudio is one device ("pipewire", "pulse") that plays on
    // the default speaker. Their ALSA plugins take a sink as argument; such a name is opened directly (PaAlsaStreamInfo),
    // so the mic monitor plays on the speaker the song plays on.
    private static readonly (string Plugin, string Argument)[] SinkPlugins = [("pipewire", "NODE"), ("pulse", "DEVICE")];

    /// <summary>"pipewire:NODE=&lt;sink&gt;" (or PulseAudio's), with the first plugin listed; null without one, or for a
    /// name ALSA would split (",", quotes, spaces).</summary>
    internal static string? SinkPcm(string sinkName, IEnumerable<string> deviceNames)
    {
        if (sinkName.Length == 0 || sinkName.AsSpan().IndexOfAny(",\" '") >= 0)
        {
            return null;
        }

        List<string> names = [.. deviceNames];
        return SinkPlugins.Where(p => names.Contains(p.Plugin)).Select(p => $"{p.Plugin}:{p.Argument}={sinkName}").FirstOrDefault();
    }

    internal static bool IsSinkPcm(string deviceId) => SinkPlugins.Any(p => deviceId.StartsWith($"{p.Plugin}:{p.Argument}=", StringComparison.Ordinal));

    private AudioDeviceInfo? PluginOf(string sinkPcm) => _devices.FirstOrDefault(d => d.Name == sinkPcm[..sinkPcm.IndexOf(':')]);

    private const int PaAlsa = 8; // PaHostApiTypeId.paALSA
    private const int PaUseHostApiSpecificDeviceSpecification = -2;

    /// <summary>PaAlsaStreamInfo (pa_linux_alsa.h), version 1; the device string is read during Pa_OpenStream.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PaAlsaStreamInfo
    {
        public nuint Size;
        public int HostApiType;
        public nuint Version;
        public nint DeviceString;
    }

    public bool RefreshDevices()
    {
        lock (InitLock)
        {
            if (_streams.Count > 0)
            {
                return false;
            }

            PortAudioSharp.PortAudio.Terminate();
            _initialised = false;
            Initialise();
            return true;
        }
    }

    private void Initialise()
    {
        lock (InitLock)
        {
            if (!_initialised)
            {
                PortAudioSharp.PortAudio.Initialize();
                _initialised = true;
            }

            List<AudioDeviceInfo> list = [];
            Dictionary<string, int> index = [];
            int defIn = PortAudioSharp.PortAudio.DefaultInputDevice;
            int defOut = PortAudioSharp.PortAudio.DefaultOutputDevice;
            int wasapi = WasapiHostApi();
            if (wasapi >= 0)
            {
                // The global defaults are MME's; WASAPI has its own.
                PaHostApiInfo api = Marshal.PtrToStructure<PaHostApiInfo>(Pa_GetHostApiInfo(wasapi));
                defIn = api.DefaultInputDevice;
                defOut = api.DefaultOutputDevice;
            }

            for (int i = 0; i < PortAudioSharp.PortAudio.DeviceCount; i++)
            {
                DeviceInfo d = PortAudioSharp.PortAudio.GetDeviceInfo(i);
                if (wasapi >= 0 && d.hostApi != wasapi)
                {
                    continue;
                }

                string id = d.name;
                // Two identical names (rare: identical dongles without serials) get a suffix so both stay addressable.
                int n = 2;
                while (index.ContainsKey(id))
                {
                    id = $"{d.name} ({n++})";
                }

                index[id] = i;
                list.Add(new AudioDeviceInfo(id, d.name, d.maxInputChannels, d.maxOutputChannels, d.defaultSampleRate, i == defIn, i == defOut));
            }

            _devices = list;
            _indexById = index;
        }
    }

    /// <summary>
    /// Windows: PortAudio lists every device once per host API (MME, DirectSound, WASAPI, WDM-KS) plus virtual ones
    /// ("Microsoft Sound Mapper", "Primary Sound Driver"), so one laptop mic showed up five times. Only WASAPI's are
    /// kept: full names (MME cuts them at 31 characters), the same names mpv's output list and the Windows sound
    /// settings show, and the lowest shared-mode latency. -1 elsewhere (one host API) or when WASAPI is missing.
    /// </summary>
    private static int WasapiHostApi() => OperatingSystem.IsWindows() ? Math.Max(-1, Pa_HostApiTypeIdToHostApiIndex(PaWasapi)) : -1;

    private const int PaWasapi = 13; // PaHostApiTypeId.paWASAPI
    private const uint PaWinWasapiExclusive = 1;

    /// <summary>PaWasapiStreamInfo (pa_win_wasapi.h), version 1; PortAudio copies it during Pa_OpenStream.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PaWasapiStreamInfo
    {
        public uint Size;
        public int HostApiType;
        public uint Version;
        public uint Flags;
        public uint ChannelMask;
        public nint HostProcessorOutput;
        public nint HostProcessorInput;
        public int ThreadPriority;
        public int StreamCategory;
        public int StreamOption;
    }

    [DllImport("portaudio")]
    private static extern int Pa_HostApiTypeIdToHostApiIndex(int type);

    [DllImport("portaudio")]
    private static extern nint Pa_GetHostApiInfo(int hostApi);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PaHostApiInfo
    {
        public readonly int StructVersion;
        public readonly int Type;
        public readonly nint Name;
        public readonly int DeviceCount;
        public readonly int DefaultInputDevice;
        public readonly int DefaultOutputDevice;
    }

    public IAudioLine OpenInput(string deviceId, int channels, double? sampleRateHz, AudioInputCallback callback)
    {
        _log.LogInformation("Opening input {Device}", deviceId);
        return _watchdog.Open(deviceId, () =>
        {
            PaStream stream;
            lock (InitLock)
            {
                stream = OpenInputLocked(deviceId, channels, sampleRateHz, callback);
            }

            stream.Start();
            _log.LogInformation("Input started: {Device}", deviceId);
            return stream;
        });
    }

    public IAudioLine OpenOutput(string deviceId, int channelOffset, double? sampleRateHz, AudioOutputCallback callback)
    {
        return _watchdog.Open(deviceId, () =>
        {
            PaStream stream;
            lock (InitLock)
            {
                stream = OpenOutputLocked(deviceId, channelOffset, sampleRateHz, callback);
            }

            stream.Start();
            return stream;
        });
    }

    private unsafe PaStream OpenInputLocked(string deviceId, int channels, double? sampleRateHz, AudioInputCallback callback)
    {
        (int index, DeviceInfo info) = Resolve(deviceId);
        channels = Math.Clamp(channels, 1, Math.Max(1, info.maxInputChannels));
        double rate = sampleRateHz ?? info.defaultSampleRate;
        StreamParameters p = new()
        {
            device = index,
            channelCount = channels,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = info.defaultLowInputLatency,
            hostApiSpecificStreamInfo = nint.Zero,
        };

        // Windows' shared mode mixes a stereo device down to its "Default Format" in the Sound settings, which is
        // often mono for USB mics: a SingStar dongle (mic 1 left, mic 2 right) then delivered the sum of both mics on
        // both channels. Exclusive mode reads the device's own channels. Refused (another app holds it exclusively,
        // exclusive mode disabled in the settings, format not native) → shared mode as before.
        if (info.hostApi == WasapiHostApi())
        {
            PaWasapiStreamInfo wasapi = new() { Size = (uint)sizeof(PaWasapiStreamInfo), HostApiType = PaWasapi, Version = 1, Flags = PaWinWasapiExclusive };
            StreamParameters exclusive = p with { hostApiSpecificStreamInfo = (nint)(&wasapi), suggestedLatency = Math.Max(info.defaultLowInputLatency, ExclusiveInputLatencySec) };
            PaStream excl = new(this, deviceId, rate, channels, channelOffset: 0);
            try
            {
                excl.Create(exclusive, null, callback, null, PortAudioSharp.PortAudio.FramesPerBufferUnspecified);
                _log.LogInformation("Input opened: {Device} ({Channels} ch @ {Rate} Hz, exclusive)", deviceId, channels, rate);
                return excl;
            }
            catch (AudioBackendException ex)
            {
                _log.LogInformation("Input {Device}: exclusive mode refused ({Reason}), shared mode — a stereo mic may arrive as mono", deviceId, ex.Message);
            }
        }

        PaStream stream = new(this, deviceId, rate, channels, channelOffset: 0);
        stream.Create(p, null, callback, null, PortAudioSharp.PortAudio.FramesPerBufferUnspecified);
        _log.LogInformation("Input opened: {Device} ({Channels} ch @ {Rate} Hz)", deviceId, channels, rate);
        return stream;
    }

    // Exclusive mode hands the device period straight to the callback; 10 ms keeps a slow PC from dropping blocks.
    private const double ExclusiveInputLatencySec = 0.010;

    private PaStream OpenOutputLocked(string deviceId, int channelOffset, double? sampleRateHz, AudioOutputCallback callback)
    {
        if (IsSinkPcm(deviceId))
        {
            return OpenSinkOutputLocked(deviceId, sampleRateHz, callback);
        }

        (int index, DeviceInfo info) = Resolve(deviceId);
        int channels = Math.Clamp(channelOffset + 2, 2, Math.Max(2, info.maxOutputChannels));
        double rate = sampleRateHz ?? info.defaultSampleRate;
        StreamParameters p = new()
        {
            device = index,
            channelCount = channels,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = info.defaultLowOutputLatency,
            hostApiSpecificStreamInfo = nint.Zero,
        };

        PaStream stream = new(this, deviceId, rate, channels, channelOffset);
        stream.Create(null, p, null, callback, OutputBlockFrames);
        _log.LogInformation("Output opened: {Device} (ch {From}-{To} of {Channels} @ {Rate} Hz)", deviceId, channelOffset + 1, channelOffset + 2, channels, rate);
        return stream;
    }

    private unsafe PaStream OpenSinkOutputLocked(string deviceId, double? sampleRateHz, AudioOutputCallback callback)
    {
        AudioDeviceInfo plugin = PluginOf(deviceId) ?? throw new AudioBackendException(Text.F("audio.device_missing", "Audio device not found: {0}", deviceId));
        DeviceInfo info = PortAudioSharp.PortAudio.GetDeviceInfo(_indexById[plugin.Id]);
        double rate = sampleRateHz ?? info.defaultSampleRate;
        nint name = Marshal.StringToHGlobalAnsi(deviceId);
        try
        {
            PaAlsaStreamInfo alsa = new() { Size = (nuint)sizeof(PaAlsaStreamInfo), HostApiType = PaAlsa, Version = 1, DeviceString = name };
            StreamParameters p = new()
            {
                device = PaUseHostApiSpecificDeviceSpecification,
                channelCount = 2,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = info.defaultLowOutputLatency,
                hostApiSpecificStreamInfo = (nint)(&alsa),
            };

            PaStream stream = new(this, deviceId, rate, 2, channelOffset: 0);
            stream.Create(null, p, null, callback, OutputBlockFrames);
            _log.LogInformation("Output opened: {Device} (2 ch @ {Rate} Hz)", deviceId, rate);
            return stream;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    private (int, DeviceInfo) Resolve(string deviceId)
    {
        if (!_indexById.TryGetValue(deviceId, out int index))
        {
            throw new AudioBackendException(Text.F("audio.device_missing", "Audio device not found: {0}", deviceId));
        }

        return (index, PortAudioSharp.PortAudio.GetDeviceInfo(index));
    }

    internal void Register(PaStream s)
    {
        lock (InitLock)
        {
            _streams.Add(s);
        }
    }

    internal void Unregister(PaStream s)
    {
        lock (InitLock)
        {
            _streams.Remove(s);
        }
    }

    public void Dispose()
    {
        foreach (PaStream s in _streams.ToArray())
        {
            s.Dispose();
        }

        lock (InitLock)
        {
            if (_initialised)
            {
                PortAudioSharp.PortAudio.Terminate();
                _initialised = false;
            }
        }
    }

    /// <summary>One PortAudio stream. The callback marshals raw pointers into spans and forwards them.</summary>
    internal sealed unsafe class PaStream(PortAudioBackend owner, string deviceId, double rate, int channels, int channelOffset) : IAudioLine
    {
        private PaNativeStream? _stream;
        private AudioInputCallback? _input;
        private AudioOutputCallback? _output;
        private PaNativeStream.Callback? _paCallback; // kept alive: PortAudio holds only the unmanaged thunk

        public string DeviceId => deviceId;
        public double SampleRateHz => rate;
        public int Channels => channels;
        public int ChannelOffset => channelOffset;
        public bool IsActive => _stream?.IsActive ?? false;

        /// <summary>Opens the device (Pa_OpenStream), under the backend's lock; registered from here on, so no refresh tears it down.</summary>
        public void Create(StreamParameters? inParams, StreamParameters? outParams, AudioInputCallback? input, AudioOutputCallback? output, uint framesPerBuffer)
        {
            _input = input;
            _output = output;
            _paCallback = OnCallback;
            try
            {
                _stream = new PaNativeStream(inParams, outParams, rate, framesPerBuffer, StreamFlags.ClipOff, _paCallback, null);
            }
            catch (PortAudioException ex)
            {
                throw new AudioBackendException($"{deviceId}: {ex.Message}", ex);
            }

            owner.Register(this);
        }

        /// <summary>Starts the callbacks (Pa_StartStream) — the call that can block in the driver. Closes the stream if refused.</summary>
        public void Start()
        {
            try
            {
                _stream!.Start();
            }
            catch (PortAudioException ex)
            {
                Dispose();
                throw new AudioBackendException($"{deviceId}: {ex.Message}", ex);
            }
        }

        // Set once if our callback threw; from then on the stream plays silence. Logged on Dispose (no logging here).
        private volatile Exception? _failure;

        // Drop-outs the OS reported (crackling evidence): counted in the callback, logged once on Dispose.
        private int _inputUnderflows, _inputOverflows, _outputUnderflows, _outputOverflows;

        private StreamCallbackResult OnCallback(nint input, nint output, uint frameCount, ref StreamCallbackTimeInfo timeInfo, StreamCallbackFlags flags, nint userData)
        {
            int frames = (int)frameCount;
            if (flags != 0)
            {
                if ((flags & StreamCallbackFlags.InputUnderflow) != 0) { _inputUnderflows++; }
                if ((flags & StreamCallbackFlags.InputOverflow) != 0) { _inputOverflows++; }
                if ((flags & StreamCallbackFlags.OutputUnderflow) != 0) { _outputUnderflows++; }
                if ((flags & StreamCallbackFlags.OutputOverflow) != 0) { _outputOverflows++; }
            }

            Span<float> outSpan = output != 0 ? new((void*)output, frames * channels) : default;
            outSpan.Clear();
            if (_failure is not null)
            {
                return StreamCallbackResult.Continue;
            }

            // An exception escaping into CoreAudio / WASAPI's thread kills the process. A bug in our DSP must cost
            // at most this stream's sound, never the party.
            try
            {
                if (_input is not null && input != 0)
                {
                    _input(new ReadOnlySpan<float>((void*)input, frames * channels), frames, channels);
                }

                if (_output is not null && output != 0)
                {
                    _output(outSpan, frames, channels);
                }
            }
            catch (Exception ex)
            {
                _failure = ex;
                outSpan.Clear();
            }

            return StreamCallbackResult.Continue;
        }

        /// <summary>Returns after the stop timeout at the latest; a stop the driver holds finishes (and unregisters) later.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _stream, null) is { } stream)
            {
                owner._watchdog.Stop(deviceId, () => Close(stream));
            }
        }

        private void Close(PaNativeStream stream)
        {
            try
            {
                if (!stream.IsStopped)
                {
                    stream.Stop();
                }
            }
            catch (PortAudioException)
            {
                // Device may already be gone; closing still releases the handle.
            }

            stream.Dispose();
            owner.Unregister(this);
            if (_failure is { } failure)
            {
                owner._log.LogError(failure, "Audio callback failed on {Device}; the stream played silence from then on", deviceId);
            }

            // Each of these is an audible drop-out: the OS had no data in time (underflow) or had to drop some (overflow).
            if (_inputUnderflows + _inputOverflows + _outputUnderflows + _outputOverflows > 0)
            {
                owner._log.LogWarning("{Device}: drop-outs — input underflow {InU}, input overflow {InO}, output underflow {OutU}, output overflow {OutO}",
                    deviceId, _inputUnderflows, _inputOverflows, _outputUnderflows, _outputOverflows);
            }
        }
    }
}
