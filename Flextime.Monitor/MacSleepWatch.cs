using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Flextime.Monitor;

/// <summary>
/// The system power notifications on macOS: IOKit asks before it
/// sleeps and waits for an answer, for at most 30 s.  A sleep the user
/// asked for (the lid, the menu) cannot be refused, only answered late,
/// and this answers within <see cref="SleepWatch.Hold"/>.
/// </summary>
/// <remarks>
/// https://developer.apple.com/library/archive/qa/qa1340/_index.html
/// The callbacks come on a dispatch queue of their own, so there is no
/// run loop to keep.  Needs no rights: any user process may register.
/// </remarks>
internal sealed unsafe partial class MacSleepWatch : IAsyncDisposable
{
    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string LibSystem = "/usr/lib/libSystem.dylib";

    // iokit_common_msg(0x270) and (0x280).
    private const uint CanSystemSleep = 0xe0000270;
    private const uint SystemWillSleep = 0xe0000280;

    private readonly Func<Task> beforeSleep;
    private readonly ILogger logger;

    private uint rootPort;
    private IntPtr notifyPort;
    private uint notifier;
    private IntPtr queue;
    private GCHandle self;

    private MacSleepWatch(Func<Task> beforeSleep, ILogger logger)
    {
        this.beforeSleep = beforeSleep;
        this.logger = logger;
    }

    public static MacSleepWatch? Start(Func<Task> beforeSleep, ILogger logger)
    {
        var watch = new MacSleepWatch(beforeSleep, logger);

        watch.self = GCHandle.Alloc(watch);

        watch.rootPort = IORegisterForSystemPower(GCHandle.ToIntPtr(watch.self), out watch.notifyPort, &OnPower, out watch.notifier);

        if (watch.rootPort == 0)
        {
            watch.self.Free();
            logger.LogWarning("Registering for sleep notifications failed; measuring as before.");
            return null;
        }

        watch.queue = dispatch_queue_create("se.flextime.sleep", IntPtr.Zero);
        IONotificationPortSetDispatchQueue(watch.notifyPort, watch.queue);

        logger.LogDebug("Watching for sleep.");

        return watch;
    }

    [UnmanagedCallersOnly]
    private static void OnPower(IntPtr refcon, uint service, uint messageType, IntPtr argument)
    {
        // An exception that leaves an unmanaged callback ends the process.
        try
        {
            if (GCHandle.FromIntPtr(refcon).Target is not MacSleepWatch watch)
            {
                return;
            }

            switch (messageType)
            {
                // Asked whether an idle sleep may go ahead: always yes.
                // Unanswered, the system would wait 30 s.
                case CanSystemSleep:
                    IOAllowPowerChange(watch.rootPort, argument);
                    break;

                case SystemWillSleep:
                    try
                    {
                        // Blocks this queue, not the system, and for at
                        // most the hold.  The measurement's continuations
                        // run on the thread pool, not here.
                        SleepWatch.Run(watch.beforeSleep, watch.logger).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        IOAllowPowerChange(watch.rootPort, argument);
                    }
                    break;
            }
        }
        catch
        {
            // Nothing to log with safely here; the sleep was answered in
            // the finally above, or not asked for.
        }
    }

    public ValueTask DisposeAsync()
    {
        if (rootPort != 0)
        {
            IODeregisterForSystemPower(ref notifier);
            IOServiceClose(rootPort);
            IONotificationPortDestroy(notifyPort);
            dispatch_release(queue);
            rootPort = 0;

            // The handle is kept: a callback already on the queue may
            // still look it up, and listen ends soon after anyway.
        }

        return ValueTask.CompletedTask;
    }

    [LibraryImport(IOKit)]
    private static partial uint IORegisterForSystemPower(
        IntPtr refcon,
        out IntPtr thePortRef,
        delegate* unmanaged<IntPtr, uint, uint, IntPtr, void> callback,
        out uint notifier);

    [LibraryImport(IOKit)]
    private static partial int IOAllowPowerChange(uint kernelPort, IntPtr notificationId);

    [LibraryImport(IOKit)]
    private static partial int IODeregisterForSystemPower(ref uint notifier);

    [LibraryImport(IOKit)]
    private static partial int IOServiceClose(uint connect);

    [LibraryImport(IOKit)]
    private static partial void IONotificationPortSetDispatchQueue(IntPtr notify, IntPtr queue);

    [LibraryImport(IOKit)]
    private static partial void IONotificationPortDestroy(IntPtr notify);

    [LibraryImport(LibSystem, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr dispatch_queue_create(string label, IntPtr attr);

    [LibraryImport(LibSystem)]
    private static partial void dispatch_release(IntPtr queue);
}
