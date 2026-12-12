using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Flextime.Monitor;

/// <summary>
/// Hears of a coming sleep and holds it for a moment, so that input in
/// the minute before the lid closed is measured before the next tick,
/// which only comes after the wake.  macOS, Linux and Windows.
/// </summary>
public static class SleepWatch
{
    /// <summary>
    /// The longest sleep is ever held, whether or not the measurement is
    /// done by then.  Well under what the systems allow themselves (30 s
    /// on macOS, logind's InhibitDelayMaxSec, 5 s by default), so that
    /// neither ever has to step in.
    /// </summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Starts watching, or returns null where there is nothing to watch
    /// or the watch could not start: then listen measures as before.
    /// Never throws.
    /// </summary>
    public static async Task<IAsyncDisposable?> Start(Func<Task> beforeSleep, ILogger logger)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return MacSleepWatch.Start(beforeSleep, logger);
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return await LinuxSleepWatch.Start(beforeSleep, logger);
            }

            if (OperatingSystem.IsWindows())
            {
                return WindowsSleepWatch.Start(beforeSleep, logger);
            }

            logger.LogInformation("Measuring on sleep is for macOS, Linux and Windows.");
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Watching for sleep failed; measuring as before.");
        }

        return null;
    }

    /// <summary>
    /// Runs <paramref name="beforeSleep"/> for at most <see cref="Hold"/>.
    /// Never throws: whatever happens, the caller lets the sleep go on.
    /// </summary>
    internal static async Task Run(Func<Task> beforeSleep, ILogger logger)
    {
        try
        {
            var mark = beforeSleep();

            if (await Task.WhenAny(mark, Task.Delay(Hold)) != mark)
            {
                logger.LogWarning("The measurement before sleep took longer than {Hold}; sleep goes on.", Hold);

                // Observed, so that a late failure is not unobserved.
                _ = mark.ContinueWith(
                    task => logger.LogWarning(task.Exception, "The measurement before sleep failed."),
                    TaskContinuationOptions.OnlyOnFaulted);

                return;
            }

            await mark;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The measurement before sleep failed.");
        }
    }
}
