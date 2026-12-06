using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace UltrastarDJ.Audio.PortAudio;

/// <summary>
/// Puts a time limit on driver calls that can block forever. On macOS, starting or stopping a stream waits for
/// CoreAudio's IO thread, and with some devices that never comes: a SingStar dongle while a sound-tool app (volume
/// mixer, mic mute) holds it, or a first open that took 44 s. The call cannot be cancelled, so it runs on its own
/// thread; the caller waits only up to the timeout. A device whose call is still running is "stuck": opening it fails at
/// once (no second thread blocking on the same driver) until the call returns. An open that returns late is closed
/// right away: nobody is waiting for it any more.
/// </summary>
internal sealed class DeviceWatchdog(TimeSpan openTimeout, TimeSpan stopTimeout, ILogger log)
{
    // Device id → driver calls still running after their caller gave up.
    private readonly Dictionary<string, int> _stuck = [];

    public bool IsStuck(string deviceId)
    {
        lock (_stuck)
        {
            return _stuck.ContainsKey(deviceId);
        }
    }

    /// <summary>Runs <paramref name="open"/>; its result, or its own exception, or <see cref="AudioDeviceNotRespondingException"/>.</summary>
    public T Open<T>(string deviceId, Func<T> open) where T : IDisposable
    {
        if (IsStuck(deviceId))
        {
            log.LogWarning("{Device} is still not responding; not opened", deviceId);
            throw new AudioDeviceNotRespondingException(deviceId);
        }

        Task<T> call = Task.Factory.StartNew(open, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (Task.WaitAny([call], openTimeout) == 0)
        {
            return call.GetAwaiter().GetResult();
        }

        GiveUp(deviceId, call, "open", openTimeout, () => call.Result.Dispose());
        throw new AudioDeviceNotRespondingException(deviceId);
    }

    /// <summary>Runs <paramref name="stop"/>; returns after it, or after the timeout with the stop still running.</summary>
    public void Stop(string deviceId, Action stop)
    {
        Task call = Task.Factory.StartNew(stop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (Task.WaitAny([call], stopTimeout) == 0)
        {
            call.GetAwaiter().GetResult();
            return;
        }

        GiveUp(deviceId, call, "stop", stopTimeout, null);
    }

    private void GiveUp(string deviceId, Task call, string what, TimeSpan timeout, Action? closeLate)
    {
        long since = Stopwatch.GetTimestamp();
        lock (_stuck)
        {
            _stuck[deviceId] = _stuck.GetValueOrDefault(deviceId) + 1;
        }

        log.LogWarning("{Device} did not answer within {Timeout:F0} s ({What}); continuing without it", deviceId, timeout.TotalSeconds, what);
        call.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
            {
                closeLate?.Invoke();
            }

            lock (_stuck)
            {
                if (--_stuck[deviceId] == 0)
                {
                    _stuck.Remove(deviceId);
                }
            }

            log.LogInformation("{Device} answered {Seconds:F0} s late ({What}{Failed})", deviceId, timeout.TotalSeconds + Stopwatch.GetElapsedTime(since).TotalSeconds,
                what, t.IsFaulted ? ", failed: " + t.Exception?.InnerException?.Message : "");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
