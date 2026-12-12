using Flextime.Monitor;
using Microsoft.Extensions.Logging.Abstractions;

namespace Test.Flextime;

/// <summary>
/// Which Windows power notifications measure before sleep: one
/// measurement per sleep, at the display turning off or the suspend,
/// whichever comes first.
/// </summary>
public class SleepSignalsTests
{
    private static SleepSignals Registered(uint initial = SleepSignals.DisplayOn)
    {
        var signals = new SleepSignals();

        // Windows sends the current state as the watch registers.
        Assert.False(signals.OnDisplayState(initial));

        return signals;
    }

    [Theory]
    [InlineData(SleepSignals.DisplayOn)]
    [InlineData(SleepSignals.DisplayOff)]
    [InlineData(SleepSignals.DisplayDimmed)]
    public void The_state_sent_at_registration_never_measures(uint state)
    {
        Assert.False(new SleepSignals().OnDisplayState(state));
    }

    [Fact]
    public void Modern_Standby_measures_at_display_off_and_not_again_at_the_suspend()
    {
        var signals = Registered();

        Assert.True(signals.OnDisplayState(SleepSignals.DisplayOff));
        Assert.False(signals.OnSuspend());
    }

    [Fact]
    public void S3_measures_at_the_suspend_and_not_again_at_display_off()
    {
        var signals = Registered();

        Assert.True(signals.OnSuspend());
        Assert.False(signals.OnDisplayState(SleepSignals.DisplayOff));
    }

    [Fact]
    public void Dimming_neither_measures_nor_resets()
    {
        var signals = Registered();

        Assert.False(signals.OnDisplayState(SleepSignals.DisplayDimmed));
        Assert.True(signals.OnDisplayState(SleepSignals.DisplayOff));
        Assert.False(signals.OnDisplayState(SleepSignals.DisplayDimmed));
        Assert.False(signals.OnSuspend());
    }

    [Fact]
    public void Each_sleep_measures_once_after_the_display_comes_on()
    {
        var signals = Registered();

        Assert.True(signals.OnDisplayState(SleepSignals.DisplayOff));
        Assert.False(signals.OnDisplayState(SleepSignals.DisplayOff));
        Assert.False(signals.OnDisplayState(SleepSignals.DisplayOn));
        Assert.True(signals.OnDisplayState(SleepSignals.DisplayOff));
    }

    [Fact]
    public void A_resume_lets_the_next_suspend_measure()
    {
        // A wake the display never shows, such as a timer's.
        var signals = Registered();

        Assert.True(signals.OnSuspend());
        signals.OnResume();
        Assert.True(signals.OnSuspend());
    }

    [Fact]
    public void A_display_off_at_registration_does_not_hide_the_suspend()
    {
        var signals = Registered(SleepSignals.DisplayOff);

        Assert.True(signals.OnSuspend());
    }

    [Fact]
    public async Task The_watch_starts_on_Windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The Windows power notifications.");

        var watch = await SleepWatch.Start(() => Task.CompletedTask, NullLogger.Instance);

        Assert.NotNull(watch);
        await watch.DisposeAsync();
    }
}
