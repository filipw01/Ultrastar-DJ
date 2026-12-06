using Microsoft.Extensions.Logging.Abstractions;
using UltrastarDJ.Audio.PortAudio;

namespace UltrastarDJ.Audio.Tests;

/// <summary>
/// A device whose driver never returns from start/stop (macOS: a SingStar dongle held by a sound-tool app) must not
/// freeze the caller: it gets an answer within the timeout, and the device is skipped until the call returns.
/// </summary>
public class DeviceWatchdogTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    private static DeviceWatchdog Watchdog() => new(Short, Short, NullLogger.Instance);

    private sealed class Line : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Open_ThatAnswers_ReturnsItsResult()
    {
        Line line = new();
        Assert.Same(line, Watchdog().Open("mic", () => line));
    }

    [Fact]
    public void Open_ThatFails_RethrowsTheOriginalException()
    {
        Assert.Throws<AudioBackendException>(() => Watchdog().Open<Line>("mic", () => throw new AudioBackendException("refused")));
    }

    [Fact]
    public void Open_ThatHangs_ThrowsNotRespondingWithinTheTimeout_AndMarksTheDeviceStuck()
    {
        DeviceWatchdog dog = Watchdog();
        using ManualResetEventSlim release = new();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        AudioDeviceNotRespondingException ex = Assert.Throws<AudioDeviceNotRespondingException>(() => dog.Open("mic", () => { release.Wait(); return new Line(); }));

        Assert.Equal("mic", ex.DeviceId);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2));
        Assert.True(dog.IsStuck("mic"));
        Assert.False(dog.IsStuck("other mic"));
        release.Set();
    }

    [Fact]
    public void Open_OnAStuckDevice_FailsAtOnce_WithoutCallingTheDriver()
    {
        DeviceWatchdog dog = Watchdog();
        using ManualResetEventSlim release = new();
        Assert.Throws<AudioDeviceNotRespondingException>(() => dog.Open("mic", () => { release.Wait(); return new Line(); }));

        bool called = false;
        Assert.Throws<AudioDeviceNotRespondingException>(() => dog.Open("mic", () => { called = true; return new Line(); }));

        Assert.False(called);
        release.Set();
    }

    [Fact]
    public void Open_ThatAnswersLate_IsClosed_AndTheDeviceCanBeOpenedAgain()
    {
        DeviceWatchdog dog = Watchdog();
        using ManualResetEventSlim release = new();
        Line late = new();
        Assert.Throws<AudioDeviceNotRespondingException>(() => dog.Open("mic", () => { release.Wait(); return late; }));

        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !dog.IsStuck("mic"), TimeSpan.FromSeconds(2)));
        Assert.True(late.Disposed);
        Line again = new();
        Assert.Same(again, dog.Open("mic", () => again));
    }

    [Fact]
    public void Stop_ThatHangs_ReturnsWithinTheTimeout_AndFinishesLater()
    {
        DeviceWatchdog dog = Watchdog();
        using ManualResetEventSlim release = new();
        bool finished = false;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        dog.Stop("mic", () => { release.Wait(); finished = true; });

        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2));
        Assert.True(dog.IsStuck("mic"));
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => !dog.IsStuck("mic"), TimeSpan.FromSeconds(2)));
        Assert.True(finished);
    }

    [Fact]
    public void Stop_ThatAnswers_RunsBeforeReturning()
    {
        bool finished = false;
        Watchdog().Stop("mic", () => finished = true);
        Assert.True(finished);
    }
}
