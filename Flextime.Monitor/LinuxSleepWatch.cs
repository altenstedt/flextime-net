using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Flextime.Monitor;

/// <summary>
/// logind's sleep signal on Linux.  A delay inhibitor makes logind wait
/// for it before sleeping, for at most InhibitDelayMaxSec (5 s by
/// default), and it is let go within <see cref="SleepWatch.Hold"/>.
/// Never a block inhibitor: that one could hold sleep off for good.
/// </summary>
/// <remarks>
/// https://systemd.io/INHIBITOR_LOCKS/
/// The inhibitor is a file descriptor, closed by the kernel if listen
/// dies, so a crash releases it too.  polkit lets any user take a delay
/// inhibitor by default; where it is refused, listen measures as before.
/// Written by hand rather than generated: two members of one interface.
/// </remarks>
internal sealed class LinuxSleepWatch : IAsyncDisposable
{
    private const string Destination = "org.freedesktop.login1";
    private const string ObjectPath = "/org/freedesktop/login1";
    private const string Interface = "org.freedesktop.login1.Manager";

    private readonly DBusConnection connection;
    private readonly Func<Task> beforeSleep;
    private readonly ILogger logger;

    private IDisposable? signal;
    private SafeFileHandle? inhibitor;

    private LinuxSleepWatch(DBusConnection connection, Func<Task> beforeSleep, ILogger logger)
    {
        this.connection = connection;
        this.beforeSleep = beforeSleep;
        this.logger = logger;
    }

    public static async Task<LinuxSleepWatch?> Start(Func<Task> beforeSleep, ILogger logger)
    {
        if (string.IsNullOrEmpty(DBusAddress.System))
        {
            logger.LogWarning("No D-Bus system bus found; measuring before sleep is off.");
            return null;
        }

        var connection = new DBusConnection(DBusAddress.System);

        try
        {
            await connection.ConnectAsync();

            var watch = new LinuxSleepWatch(connection, beforeSleep, logger);

            // Subscribed first, so that no sleep falls between taking the
            // inhibitor and hearing of it.
            watch.signal = await connection.WatchSignalAsync(
                Destination, ObjectPath, Interface, "PrepareForSleep",
                static (Message message, object? _) => message.GetBodyReader().ReadBool(),
                (Notification<bool> notification) => watch.OnPrepareForSleep(notification),
                ObserverFlags.EmitOnReaderFailed,
                emitOnCapturedContext: false);

            await watch.Inhibit();

            logger.LogDebug("Watching for sleep.");

            return watch;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async ValueTask OnPrepareForSleep(Notification<bool> notification)
    {
        if (notification.IsCompletion)
        {
            // The handler ends here; listen goes on measuring as before.
            logger.LogError(notification.CompletionReason, "Watching for sleep ended.");
            Release();
            return;
        }

        if (!notification.HasValue)
        {
            return;
        }

        try
        {
            if (notification.Value)
            {
                await SleepWatch.Run(beforeSleep, logger);

                Release();
            }
            else
            {
                // Awake: hold the next sleep too.
                await Inhibit();
            }
        }
        catch (Exception exception)
        {
            // A handler that throws closes the connection.
            logger.LogWarning(exception, "Handling sleep failed.");
            Release();
        }
    }

    private async Task Inhibit()
    {
        var handle = await connection.CallMethodAsync(CreateMessage(),
            static (Message message, object? _) => message.GetBodyReader().ReadHandle<SafeFileHandle>(),
            null);

        Interlocked.Exchange(ref inhibitor, handle)?.Dispose();

        MessageBuffer CreateMessage()
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: Destination,
                path: ObjectPath,
                @interface: Interface,
                signature: "ssss",
                member: "Inhibit");
            writer.WriteString("sleep");
            writer.WriteString("Flextime");
            writer.WriteString("Record the last minute of use");
            writer.WriteString("delay");
            return writer.CreateMessage();
        }
    }

    private void Release() => Interlocked.Exchange(ref inhibitor, null)?.Dispose();

    public ValueTask DisposeAsync()
    {
        signal?.Dispose();
        Release();
        connection.Dispose();

        return ValueTask.CompletedTask;
    }
}
