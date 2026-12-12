using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Tmds.DBus.Protocol;

namespace Flextime.Monitor;

public class UserInputMonitor(
    ILogger<UserInputMonitor> logger,
    UserInputMonitorOptions options,
    PlaceRecorder? placeRecorder = null)
{
    // Network changes come in bursts while an interface comes up; one
    // sample after it settles is enough.
    private static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(2);

    // configd resolves the router's hardware address shortly after the
    // address itself, so a sample that found a router without one is
    // repeated a few times.
    private static readonly TimeSpan PendingRetryDelay = TimeSpan.FromSeconds(5);
    private const int PendingRetries = 6;

    private readonly TimeSpan interval = TimeSpan.FromMinutes(1);
    private readonly TimeSpan fileTimeLimit = TimeSpan.FromHours(1);
    private readonly List<Measurement> measurements = [];

    // Mark is called both from the Run loop and from session switch events,
    // which arrive on other threads.
    private readonly SemaphoreSlim markSemaphore = new(1, 1);

    private DateTimeOffset? lastFlush;
    private string? lastPath;

    // The zone the current file was started in.  A file holds one zone,
    // and sync uploads it under that zone: relabelling a file that was
    // already uploaded would send its minutes again, under another day.
    private string? lastZone;

    // The last unknown zone warned about.
    private string? unknownZone;

    // The router in effect when the computer took up its current zone.
    private ulong? zoneRouter;

    // The zone last handed to ZoneChanged.  Null at start, so the first
    // file publishes its zone too, whatever listen wrote before it.
    private string? publishedZone;

    // How many of the measurements in memory the current file holds, and
    // how many rewrites of it in a row have failed.
    private int writtenCount;
    private int failedRewrites;

    // A file that cannot be rewritten this many times in a row, held by
    // another program or behind a permission change, is given up: what
    // it already holds stays there, and the rest goes to a new file.
    private const int MaxFailedRewrites = 5;
    private DateTimeOffset lastLogSummary = DateTimeOffset.UtcNow;
    private int lastLogSummaryCount;

    // https://github.com/tmds/Tmds.DBus
    private IdleMonitor.DBus.IdleMonitor? idleMonitor;
    private IdleMonitor.DBus.ScreenSaver? screenSaverMonitor;

    private IntPtr sessionScreenIsLockedString = IntPtr.Zero;
    private IntPtr sessionScreenLockedTimeString = IntPtr.Zero;

    private bool sessionLocked;

    // When the lock in force began, or null while unlocked.  macOS
    // tells it (CGSSessionScreenLockedTime, whole seconds); elsewhere it
    // is when the lock event came, and long ago for a lock found at
    // start.  Read only by the measurement before sleep.
    private DateTimeOffset? lockedSince;

    // Set by the first lock or unlock event, so that the state read at
    // start does not overwrite an event that arrived while it was read.
    private readonly Lock sessionLockGate = new();
    private bool sessionLockChanged;

    // When the Run loop's last idle read began: a minute is active when
    // there was input since then.  On both clocks, because each can
    // overstate the time: the wall clock across a step forward, and the
    // monotonic one, on some systems, across a sleep.  None after a
    // locked read, so the first read after unlocking keeps the old
    // limit, for an unlock that took no key or mouse input.
    private (DateTimeOffset Wall, long Monotonic)? lastScheduledRead;

    // Set when listen is asked to measure before sleep.
    private IAsyncDisposable? sleepWatch;

    // Whether a sleep since the last scheduled read was already logged.
    // The maintenance wakes in the night sleep again every quarter of
    // an hour or so, each with the same reason for no measurement.
    private bool sleepLogged;

    /// <summary>Whether a sleep watch started; see <see cref="SleepWatch"/>.</summary>
    public bool WatchingSleep => sleepWatch != null;

    private int networkGeneration;

    // The event is what makes a change take effect within seconds; the
    // recorder's own timer only covers an event that never comes, after
    // sleep for instance.  Subscribed only while location is on: the
    // subscription has a thread of its own (".NET Network Address
    // Change" on macOS), for events nothing reads with location off.
    private NetworkAddressChangedEventHandler? addressChanged;
    private NetworkAvailabilityChangedEventHandler? availabilityChanged;
    private bool watchingNetwork;

    // Whether measuring is paused.  Changes only in Begin and the Run
    // loop; read by session events, which are dropped while paused.
    private readonly PauseGate pauseGate = new();
    private DateTimeOffset? announcedPauseEnd;
    private bool pauseReadFailed;

    public async Task Initialize()
    {
        if (placeRecorder != null)
        {
            placeRecorder.Initialize(clearedAt => PlaceFiles.Last(Constants.MeasurementsFolder, clearedAt));

            WatchNetwork(placeRecorder.On);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (string.IsNullOrEmpty(DBusAddress.Session))
            {
                throw new InvalidOperationException(
                    "No D-Bus session bus address found. The monitor needs a desktop session to measure idle time.");
            }

            var connection = new DBusConnection(DBusAddress.Session);

            await connection.ConnectAsync();

            idleMonitor = new IdleMonitor.DBus.IdleMonitor(connection, "org.gnome.Mutter.IdleMonitor", "/org/gnome/Mutter/IdleMonitor/Core");
            screenSaverMonitor = new IdleMonitor.DBus.ScreenSaver(connection, "org.gnome.Mutter.IdleMonitor", "/org/gnome/ScreenSaver");
        }

        if (options.MeasureOnSleep)
        {
            sleepWatch = await SleepWatch.Start(MeasureOnSleep, logger);
        }

        if (!options.IgnoreSessionLocked) {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                SystemEvents.SessionSwitch += async (_, e) =>
                {
                    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        return;
                    }

                    // The handler is async void; an unhandled exception here
                    // would crash the process.
                    try
                    {
                        if (e.Reason == SessionSwitchReason.SessionLock) {

                            // A measurement here seems natural, or it will be dropped if
                            // the session is locked for longer than idle.
                            await Mark(Measurement.Types.Kind.Measurement);

                            await Mark(Measurement.Types.Kind.SessionLock);

                            SessionLockChanged(true);
                        }
                        // Back from fast user switching there was a lock but no
                        // unlock (seen 2026-12-12): the per-minute lock state
                        // read clears it, and measuring resumes at the next tick.
                        else if (e.Reason == SessionSwitchReason.SessionUnlock)
                        {
                            SessionLockChanged(false);

                            // Since we marked a measurement at lock, we just mark unlock now
                            await Mark(Measurement.Types.Kind.SessionUnlock);
                        }

                        logger.LogTrace("Session switch: {Reason}", e.Reason);
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(exception, "Session switch handling failed.");
                    }
                };

                // The events only tell of a change: a listener restarted
                // while the screen is locked would count input at the
                // lock screen until the next unlock and lock.
                if (SessionLockState.IsLocked() is { } locked)
                {
                    SessionLockedAtStart(locked);
                    logger.LogDebug(locked ? "Session is locked at start." : "Session is unlocked at start.");
                }
                else
                {
                    logger.LogDebug("Session lock state is unknown at start; taken as unlocked.");
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (screenSaverMonitor == null)
                {
                    throw new InvalidOperationException("Screen saver monitor not found.");
                }

                // The connection is shared with the idle reads, and a
                // handler that throws, or a signal that fails to read,
                // closes it.  So both end here, as a logged error.
                await screenSaverMonitor.WatchActiveChangedAsync((Notification<bool> notification) =>
                {
                    if (notification.HasValue)
                    {
                        try
                        {
                            var active = notification.Value;

                            SessionLockChanged(active);
                            logger.LogTrace(active ? "ScreenSaver switched to active" : "ScreenSaver switched to inactive");
                        }
                        catch (Exception exception)
                        {
                            logger.LogError(exception, "ScreenSaver exception.");
                        }
                    }
                    else if (notification.IsCompletion)
                    {
                        logger.LogError(notification.CompletionReason, "ScreenSaver exception.");
                    }
                }, ObserverFlags.EmitOnReaderFailed);

                // The signal only tells of a change, as on Windows.  Read
                // after subscribing, so that no change falls in between.
                try
                {
                    var active = await screenSaverMonitor.GetActiveAsync();

                    SessionLockedAtStart(active);
                    logger.LogDebug(active ? "ScreenSaver is active at start" : "ScreenSaver is inactive at start");
                }
                catch (Exception exception)
                {
                    // As before there was a read: unlocked until a signal
                    // says otherwise.
                    logger.LogWarning(exception, "Reading the ScreenSaver state failed; taken as inactive.");
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                // We could use DistributedNotificationCenter, but I do not know
                // how to P/Invoke that.  Instead, we use CGSession at the time
                // of measurement below.
                const string Key = "CGSSessionScreenIsLocked";
                var pointer = Marshal.StringToHGlobalUni(Key);
                sessionScreenIsLockedString = CGSession.CFStringCreateWithCharacters(IntPtr.Zero, pointer, Key.Length);

                // Only there while locked, like the key above.
                const string TimeKey = "CGSSessionScreenLockedTime";
                var timePointer = Marshal.StringToHGlobalUni(TimeKey);
                sessionScreenLockedTimeString = CGSession.CFStringCreateWithCharacters(IntPtr.Zero, timePointer, TimeKey.Length);
            }
        }
    }

    private void SessionLockChanged(bool locked)
    {
        lock (sessionLockGate)
        {
            // Windows asks again every minute: a lock that goes on keeps
            // the time it began.
            if (!locked)
            {
                lockedSince = null;
            }
            else if (!sessionLocked || lockedSince == null)
            {
                lockedSince = DateTimeOffset.UtcNow;
            }

            sessionLocked = locked;
            sessionLockChanged = true;
        }
    }

    private void SessionLockedAtStart(bool locked)
    {
        lock (sessionLockGate)
        {
            if (!sessionLockChanged)
            {
                sessionLocked = locked;
                lockedSince = locked ? DateTimeOffset.MinValue : null;
            }
        }
    }

    public async Task Run(CancellationToken token)
    {
        var lastTick = DateTimeOffset.UtcNow;

        do
        {
            // We want to create measurements as close to the interval as possible.
            // The reason is that when the user runs a client to inspect working
            // hours, we want the end time to match the clock.  Since we typically
            // resolve down to a minute, we want each measurement /and/ flush to disk
            // to happen /just/ as a new minute on the clock starts.
            var now = DateTime.UtcNow;
            var next = NextTick(now, interval);

            await Task.Delay(next.Subtract(now), token);

            // Whatever clock the delay runs on, the wall clock jumps
            // across a sleep: a long gap means a wake, and the network
            // is checked before the next measurement so that it does not
            // carry the place the lid was closed at.
            var tick = DateTimeOffset.UtcNow;
            var wake = tick - lastTick > interval * 3;

            lastTick = tick;

            var until = PausedUntilAt(tick);

            switch (pauseGate.Next(until != null))
            {
                case PauseStep.Enter:
                    AnnouncePause(until!.Value);

                    // Nothing marks the pause: it is a gap like any
                    // other, and the read after it is not the next
                    // minute's.
                    lastScheduledRead = null;
                    break;

                case PauseStep.Skip:
                    AnnouncePause(until!.Value);
                    break;

                case PauseStep.Leave:
                    logger.LogInformation("Pause ended; measuring again.");
                    announcedPauseEnd = null;

                    // Like a wake: the place is read again too.
                    await Mark(Measurement.Types.Kind.Measurement, wake: true, scheduled: true);
                    break;

                default:
                    await Mark(Measurement.Types.Kind.Measurement, wake, scheduled: true);
                    break;
            }

        } while (!token.IsCancellationRequested);
    }

    /// <summary>
    /// Starts measuring, or begins paused when a pause is in force: then
    /// nothing is written until it ends.
    /// </summary>
    public async Task Begin()
    {
        var until = PausedUntilAt(DateTimeOffset.UtcNow);

        if (pauseGate.Next(until != null) == PauseStep.Enter)
        {
            AnnouncePause(until!.Value);

            return;
        }

        await MarkStart();
    }

    /// <summary>Stops measuring; a paused listen writes nothing.</summary>
    public async Task End()
    {
        if (sleepWatch != null)
        {
            await sleepWatch.DisposeAsync();
            sleepWatch = null;
        }

        if (!pauseGate.Paused)
        {
            await MarkStop();
        }
    }

    /// <summary>
    /// The end of the pause in force at <paramref name="now"/>, or null to
    /// measure.  Never throws: a pause that cannot be read is no pause.
    /// </summary>
    public DateTimeOffset? PausedUntilAt(DateTimeOffset now)
    {
        if (options.PausedUntil == null)
        {
            return null;
        }

        try
        {
            var until = options.PausedUntil(now);

            pauseReadFailed = false;

            return until > now ? until : null;
        }
        catch (Exception exception)
        {
            if (!pauseReadFailed)
            {
                pauseReadFailed = true;
                logger.LogWarning("Reading the pause failed; measuring: {Message}", exception.Message);
            }

            return null;
        }
    }

    private void AnnouncePause(DateTimeOffset until)
    {
        if (until == announcedPauseEnd)
        {
            return;
        }

        announcedPauseEnd = until;
        logger.LogInformation("Paused until {Until:yyyy-MM-dd HH:mm (K)}.", until.ToLocalTime());
    }

    // Idle timers and the reads of them are not exact; input this close
    // before the previous read may count in both minutes.
    public static readonly TimeSpan ReadMargin = TimeSpan.FromSeconds(2);

    // Past the start of the minute by enough to absorb a delay that ends
    // early: it runs on the monotonic clock, which drifts against the
    // wall clock, and timers are coarse (about 16 ms on Windows).  With
    // a millisecond, a delay could end at :59.99, be measured there, and
    // be measured again at :00.  Timestamps are whole seconds, so this
    // still stores :00.
    public static readonly TimeSpan TickMargin = TimeSpan.FromMilliseconds(250);

    // The start of the next interval on the clock, plus the margin.
    public static DateTime NextTick(DateTime now, TimeSpan interval) => new(
        (now.Ticks / interval.Ticks + 1) * interval.Ticks + TickMargin.Ticks,
        now.Kind);

    // How recent the last input must be for a measurement to count as
    // active.  A scheduled measurement counts input since the previous
    // scheduled read: a late one, after a busy minute, covers more than
    // an interval, and a fixed limit would either miss input or count
    // one input in two minutes.  The window stays between one and three
    // intervals, past which the loop calls it a wake.  Anything else
    // (start, a wake, the first read, the read after a locked one) keeps
    // the old, generous limit.
    public static TimeSpan ActiveLimit(TimeSpan interval, TimeSpan? sinceLastRead, bool wake)
    {
        if (wake || sinceLastRead is not { } elapsed)
        {
            return interval * 1.2;
        }

        var window = elapsed < interval ? interval : elapsed > interval * 3 ? interval * 3 : elapsed;

        return window + ReadMargin;
    }

    public Task MarkStart()
    {
        // Like a wake: the place is unknown until the network is read.
        return Mark(Measurement.Types.Kind.Start, wake: true);
    }

    public Task MarkStop()
    {
        return Mark(Measurement.Types.Kind.Stop);
    }

    // How recent the last input must be for the measurement just before
    // sleep to count: input since the last scheduled read, which counted
    // what came before it, and never more than the old limit.  The tick
    // after the wake is too late for it: by then the input is as old as
    // the sleep.  A wall clock set back gives no window to go by.
    // How long before the sleep notice the lock that closing the lid
    // starts may begin: seen at 0 to 1 s, and the time macOS gives is
    // in whole seconds.
    private static readonly TimeSpan LidLock = TimeSpan.FromSeconds(5);

    public static TimeSpan SleepLimit(TimeSpan interval, TimeSpan? sinceLastRead)
    {
        var limit = interval * 1.2;

        return sinceLastRead is { } elapsed && elapsed >= TimeSpan.Zero && elapsed + ReadMargin < limit
            ? elapsed + ReadMargin
            : limit;
    }

    /// <summary>
    /// Measures right before the computer sleeps.  Gives up rather than
    /// wait for a measurement in progress, and drops a read that only
    /// comes after the wake.
    /// </summary>
    public Task MeasureOnSleep()
    {
        return Mark(Measurement.Types.Kind.Measurement, beforeSleep: DateTimeOffset.UtcNow);
    }

    private async Task Mark(Measurement.Types.Kind kind, bool wake = false, bool scheduled = false, DateTimeOffset? beforeSleep = null)
    {
        // Nothing at all is recorded while paused.
        if (pauseGate.Paused)
        {
            return;
        }

        if (beforeSleep != null)
        {
            // A tick can be waiting for the network; the sleep will not.
            if (!await markSemaphore.WaitAsync(SleepWatch.Hold))
            {
                logger.LogInformation("A measurement was in progress; none taken before sleep.");
                return;
            }
        }
        else
        {
            await markSemaphore.WaitAsync();
        }

        try
        {
            // Again, inside: a session event can wait here while the
            // loop begins a pause.
            if (pauseGate.Paused)
            {
                return;
            }

            await MarkCore(kind, wake, scheduled, beforeSleep);
        }
        finally
        {
            markSemaphore.Release();
        }
    }

    private async Task MarkCore(Measurement.Types.Kind kind, bool wake, bool scheduled, DateTimeOffset? beforeSleep)
    {
        // Stamped before the read and measured after it, so that a slow
        // read (D-Bus, on a busy desktop) widens the window rather than
        // leaving input between two windows.
        var readStarted = (Wall: DateTimeOffset.UtcNow, Monotonic: Stopwatch.GetTimestamp());

        TimeSpan idle;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
            idle = TimeSpan.FromSeconds(
                CGEventSource.SecondsSinceLastEventType(
                    CGEventSource.CGEventSourceStateID.HidSystemState,
                    CGEventSource.CGEventType.MouseAndKeyboard));

            // Figure out if the screen is locked or not.  The key is only
            // there while it is.
            var dictionary = CGSession.CGSessionCopyCurrentDictionary();

            if (dictionary == IntPtr.Zero)
            {
                // No GUI session, over SSH for instance: there is no
                // screen to lock, so idle time alone decides, as when
                // the session lock is ignored.
                sessionLocked = false;
                lockedSince = null;
            }
            else
            {
                try
                {
                    // Owned by the dictionary; not released here.
                    var sessionScreenIsLocked = CGSession.CFDictionaryGetValue(dictionary, sessionScreenIsLockedString);

                    sessionLocked = sessionScreenIsLocked != IntPtr.Zero;

                    var lockedTime = sessionLocked ? CGSession.CFDictionaryGetValue(dictionary, sessionScreenLockedTimeString) : IntPtr.Zero;

                    lockedSince = lockedTime != IntPtr.Zero && CGSession.CFNumberGetValue(lockedTime, CGSession.SInt64Type, out var seconds)
                        ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                        : null;
                }
                finally
                {
                    CGSession.CFRelease(dictionary);
                }
            }
        } else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) {
            if (idleMonitor == null)
            {
                throw new InvalidOperationException("Initialize must be called first.");
            }

            // Note that this does not take screen lock into account.  If the user
            // interacts with the computer while the screen is locked, we will
            // measure that time as well.  This is simply the way the IdleMonitor
            // API works.  It is unfortunate, but I cannot find a way to get around
            // it.
            idle = TimeSpan.FromMilliseconds(await idleMonitor.GetIdletimeAsync());
        } else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            // Idle time that cannot be read counts as idle: a minute is
            // only measured when there is input to show for it.
            idle = LastInputInfo.GetIdleTimeSinceLastInputInMilliSeconds() is { } milliseconds
                ? TimeSpan.FromMilliseconds(milliseconds)
                : TimeSpan.MaxValue;

            // Asked every minute as well as told by the events: a session
            // left by fast user switching or a dropped remote desktop can
            // come back without an unlock event, and would stay locked.
            // Not at the lock event's own measurement, which is taken
            // just before the lock and must count.
            if (scheduled && !options.IgnoreSessionLocked && SessionLockState.IsLocked() is { } locked)
            {
                SessionLockChanged(locked);
            }
        } else {
            throw new InvalidOperationException($"OS {RuntimeInformation.OSDescription} is not supported");
        }

        // Right after the read, before a locked minute returns.
        TimeSpan? sinceLastRead = null;

        if ((scheduled || beforeSleep != null) && lastScheduledRead is { } last)
        {
            var wall = DateTimeOffset.UtcNow - last.Wall;
            var monotonic = Stopwatch.GetElapsedTime(last.Monotonic);

            sinceLastRead = wall < monotonic ? wall : monotonic;
        }

        if (scheduled)
        {
            lastScheduledRead = sessionLocked ? null : readStarted;
        }

        if (scheduled || kind == Measurement.Types.Kind.Start)
        {
            sleepLogged = false;
        }

        if (beforeSleep is { } asked)
        {
            // The wall clock jumps across the sleep: a read that only
            // ran after the wake would stamp the wake, not the input.
            if (DateTimeOffset.UtcNow - asked > SleepWatch.Hold)
            {
                logger.LogInformation("The read before sleep came too late; dropped.");
                return;
            }

            var logReason = !sleepLogged;

            sleepLogged = true;

            // A lock that began well before the sleep was never undone:
            // the lid opened at the lock screen and closed again, and
            // opening it is input too.  A newer lock is the one closing
            // the lid starts as the sleep is announced, after use that
            // counts.  Without a time for the lock, the input counts.
            if (sessionLocked && lockedSince is { } since && DateTimeOffset.UtcNow - since > LidLock)
            {
                if (logReason)
                {
                    logger.LogInformation("Locked since {Since:HH:mm:ss}; no measurement before sleep.", since.ToLocalTime());
                }

                return;
            }

            var sleepLimit = SleepLimit(interval, sinceLastRead);

            if (idle >= sleepLimit)
            {
                if (logReason)
                {
                    logger.LogInformation("No input since the last read; {Seconds}s idle before sleep.", idle.TotalSeconds);
                }
            }
            else
            {
                logger.LogInformation("Measurement before sleep with {Seconds}s idle.", idle.TotalSeconds);

                measurements.Add(new Measurement
                {
                    Idle = (uint)idle.TotalSeconds,
                    Kind = kind,
                    Timestamp = (uint)DateTimeOffset.Now.ToUnixTimeSeconds()
                });

                FlushMeasurements();
                lastLogSummaryCount++;
            }

            return;
        }

        // After the idle read, which a wait for the network after a wake
        // would otherwise push past the input that woke the computer, and
        // before the measurement is stamped, so that the measurement comes
        // at or after the place it was taken at.
        //
        // Not while the screen is locked on macOS, where no measurement is
        // taken then.  In the night's dark wakes the network is half up:
        // Wi-Fi joins in some and is gone in others while the VPN's tunnel
        // stays, and every read flipped the place between the router and
        // unknown, a file write and a sync each time.  The first minute
        // after the unlock reads it again, before it is stamped.
        var holdPlaces = OperatingSystem.IsMacOS() && kind == Measurement.Types.Kind.Measurement && sessionLocked;

        var placesChanged = kind != Measurement.Types.Kind.Stop && await TickPlaces(wake, holdPlaces);

        if (kind == Measurement.Types.Kind.Start) {
            logger.LogDebug("Start measurement at {Now:o}", DateTimeOffset.Now);
        }

        if (kind == Measurement.Types.Kind.Stop) {
            logger.LogDebug("Stop measurement at {Now:o}", DateTimeOffset.Now);
        }

        if (kind == Measurement.Types.Kind.Measurement && sessionLocked) {
            logger.LogDebug("Session is locked, measurement is not added.");

            if (placesChanged)
            {
                FlushMeasurements();
            }

            return;
        }

        logger.LogTrace("Mark {Kind} with {Seconds}s idle.", kind, idle);

        var active = idle < ActiveLimit(interval, sinceLastRead, wake);

        if (active) {
            var measurement = new Measurement
            {
                Idle = (uint)idle.TotalSeconds,
                Kind = kind,
                Timestamp = (uint)DateTimeOffset.Now.ToUnixTimeSeconds()
            };

            measurements.Add(measurement);

            FlushMeasurements();

            lastLogSummaryCount++;
        }
        else if (placesChanged)
        {
            // A change of place is written when it is noticed, measured
            // minute or not, so it survives a crash or a shutdown.
            FlushMeasurements();
        }

        if (DateTimeOffset.UtcNow - lastLogSummary >= options.LogSummaryInterval) {
            switch (lastLogSummaryCount)
            {
                case 0:
                    logger.LogInformation("No measurements since {LastLogSummary:HH:mm:ss (K)}", lastLogSummary.ToLocalTime());
                    break;

                case 1:
                    logger.LogInformation("1 measurement since {LastLogSummary:HH:mm:ss (K)}", lastLogSummary.ToLocalTime());
                    break;

                default:
                    logger.LogInformation("{LastLogSummaryCount} measurements since {LastLogSummary:HH:mm:ss (K)}", lastLogSummaryCount, lastLogSummary.ToLocalTime());
                    break;
            }

            lastLogSummary = DateTimeOffset.UtcNow;
            lastLogSummaryCount = 0;
        }
    }

    public static string GetTimeZoneInfo() {
        // .NET reads the local zone once per process and keeps it, so a
        // computer that travels would go on writing the zone it started
        // in.  Read once a minute at most, so dropping the cache is cheap.
        TimeZoneInfo.ClearCachedData();

        var zone = TimeZoneInfo.Local.Id;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone, out var iana))
            {
                zone = iana;
            }
        }

        return zone;
    }

    // Follows location turned on or off, which the recorder reads every
    // tick.  Called from Initialize and under the measurement lock.
    private void WatchNetwork(bool on)
    {
        if (on == watchingNetwork)
        {
            return;
        }

        addressChanged ??= (_, _) => _ = OnNetworkChanged();
        availabilityChanged ??= (_, _) => _ = OnNetworkChanged();

        // Set first: a subscription that fails is not tried every minute,
        // and the recorder's timer still reads the network.
        watchingNetwork = on;

        try
        {
            if (on)
            {
                NetworkChange.NetworkAddressChanged += addressChanged;
                NetworkChange.NetworkAvailabilityChanged += availabilityChanged;
            }
            else
            {
                NetworkChange.NetworkAddressChanged -= addressChanged;
                NetworkChange.NetworkAvailabilityChanged -= availabilityChanged;
            }
        }
        catch (NetworkInformationException exception)
        {
            logger.LogWarning("Could not {Action} network changes: {Message}", on ? "watch" : "stop watching", exception.Message);
        }
    }

    // Never lets a failure to read the network stop a measurement.
    private async Task<bool> TickPlaces(bool wake, bool hold)
    {
        if (placeRecorder == null)
        {
            return false;
        }

        try
        {
            var update = await placeRecorder.Tick(wake, hold);

            WatchNetwork(placeRecorder.On);

            if (update.ClearedAt is { } clearedAt)
            {
                // The file being written is rewritten from memory below;
                // the clear command leaves it alone for that reason.
                var rewritten = PlaceFiles.ClearBefore(Constants.MeasurementsFolder, clearedAt, lastPath);

                logger.LogDebug("Cleared place history from {Count} files.", rewritten);
            }

            if (update.Pending)
            {
                _ = OnNetworkChanged();
            }

            return update.Changed;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Reading the place failed.");

            return false;
        }
    }

    private async Task OnNetworkChanged()
    {
        if (placeRecorder == null)
        {
            return;
        }

        try
        {
            var generation = Interlocked.Increment(ref networkGeneration);

            await Task.Delay(NetworkSettleDelay);

            // A newer event restarts the wait; the last one samples.
            for (var attempt = 0; attempt < PendingRetries && generation == Volatile.Read(ref networkGeneration); attempt++)
            {
                // Nothing is recorded while paused, places included; the
                // wake that ends the pause reads the network again.
                if (pauseGate.Paused)
                {
                    return;
                }

                // Locked, as the last minute found it: see MarkCore.  The
                // unlocked minute after it reads the network.
                if (OperatingSystem.IsMacOS() && Volatile.Read(ref sessionLocked))
                {
                    placeRecorder.Hold();

                    return;
                }

                // Read outside the lock: a slow probe must not hold up
                // the minute's measurement.
                if (await placeRecorder.ReadNetwork() is not { } sample)
                {
                    return;
                }

                PlaceUpdate update;

                await markSemaphore.WaitAsync();

                try
                {
                    if (pauseGate.Paused)
                    {
                        return;
                    }

                    update = placeRecorder.Apply(sample);

                    if (update.Changed)
                    {
                        FlushMeasurements();
                    }
                }
                finally
                {
                    markSemaphore.Release();
                }

                if (!update.Pending)
                {
                    return;
                }

                await Task.Delay(PendingRetryDelay);
            }
        }
        catch (Exception exception)
        {
            // Called from an event handler; an exception here would end
            // the process.
            logger.LogError(exception, "Reading the place after a network change failed.");
        }
    }

    private void FlushMeasurements()
    {
        var places = placeRecorder?.Places ?? [];

        // Nothing to write, and no file whose place points need rewriting.
        if (measurements.Count == 0 && places.Count == 0 && lastPath == null)
        {
            return;
        }

        var zone = options.TimeZone ?? GetTimeZoneInfo();

        // A zone .NET cannot name ("Local", when it cannot find the zone
        // files) is no zone to move to: readers skip a file in it.  The
        // file goes on in the zone it began in.  A first file in such a
        // zone keeps it, since any zone guessed here would be wrong for
        // good once uploaded.  Readers leave that file on disk.
        if (lastZone != null && zone != lastZone && !TimeZones.TryGet(zone, out _))
        {
            // Once per zone, not at every flush.
            if (zone != unknownZone)
            {
                logger.LogWarning("Time zone {Zone} is unknown; keeping {Last}.", zone, lastZone);

                unknownZone = zone;
            }

            zone = lastZone;
        }

        // The computer changed zone: this file is finished in the zone it
        // began in, and the next one begins in the new zone.
        var zoneChanged = lastPath != null && lastZone != null && zone != lastZone;

        if (zoneChanged)
        {
            // Travel comes with a new network.  On the network the old
            // zone began on, the change came from the computer's own
            // settings, or from something nearby moving its automatic
            // zone, so it is called out.  Followed all the same.
            if (zoneRouter != null && placeRecorder?.FixedRouter == zoneRouter)
            {
                logger.LogWarning("Time zone changed from {Old} to {New} on the network the old zone began on.", lastZone, zone);
            }
            else
            {
                logger.LogInformation("Time zone changed from {Old} to {New}.", lastZone, zone);
            }

            // The next file begins in it.
            PublishZone(zone);

            zone = lastZone!;
        }

        logger.LogTrace("Use time zone {Zone}.", zone);

        var measurement = new Measurements
        {
            Interval = (uint)interval.TotalSeconds,
            Zone = zone
        };
        measurement.Measurements_.AddRange(measurements);

        // Empty unless location is or was on: the file is then exactly
        // what it was before places existed.
        measurement.Places.AddRange(places);

        if ((lastFlush == null) || (lastPath == null)) {
            // Write to a new file
            var path = GetPath();
            var directory = Path.GetDirectoryName(path);

            // A file that was never written is no file to go on with.
            if (!TryReplace(path, directory, measurement))
            {
                return;
            }

            logger.LogTrace("Flushed {Path}.", path);

            lastPath = path;
            lastFlush = DateTimeOffset.Now;

            if (zone != lastZone)
            {
                zoneRouter = placeRecorder?.FixedRouter;
            }

            lastZone = zone;

            // A zone change found as a new file begins, after a rotation
            // or the first flush, never passes the zoneChanged branch.
            PublishZone(zone);
            writtenCount = measurements.Count;
            failedRewrites = 0;
        } else {
            // Rewrite the existing file with all measurements collected so
            // far.  Replaced whole, so a crash or a full disk midway never
            // leaves a truncated file for sync to trip over.  Not rotated
            // until it is written, so no measurement is cleared unwritten.
            if (!TryReplace(lastPath, null, measurement))
            {
                if (++failedRewrites >= MaxFailedRewrites)
                {
                    logger.LogError("Giving up on {File} after {Count} failed writes; going on in a new file.",
                        Path.GetFileName(lastPath), failedRewrites);

                    // What the file already holds is not written twice.
                    measurements.RemoveRange(0, writtenCount);

                    lastFlush = null;
                    lastPath = null;
                    writtenCount = 0;
                    failedRewrites = 0;

                    placeRecorder?.StartFile();
                }

                return;
            }

            logger.LogTrace("Flushed {Path}.", lastPath);

            writtenCount = measurements.Count;
            failedRewrites = 0;

            if (zoneChanged || lastFlush < DateTimeOffset.Now.Subtract(fileTimeLimit))
            {
                if (!zoneChanged)
                {
                    logger.LogDebug("File time limit {Limit} reached for file {File}.", fileTimeLimit, Path.GetFileName(lastPath));
                }

                // Create a new file for subsequent writes so that we do not create big files
                lastFlush = null;
                lastPath = null;
                writtenCount = 0;

                measurements.Clear();

                placeRecorder?.StartFile();
            }
        }
    }

    private void PublishZone(string zone)
    {
        if (zone == publishedZone || options.ZoneChanged == null)
        {
            return;
        }

        try
        {
            options.ZoneChanged(zone);
            publishedZone = zone;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only the info command reads it; the measurements matter
            // more.  The next new file tries again.
            logger.LogWarning("Could not publish the time zone {Zone}: {Message}", zone, exception.Message);
        }
    }

    // A reader holding the file open without sharing delete (a virus
    // scanner, on Windows; readers here share it) or a full disk must not
    // end listen.  The caller changes nothing when this fails, so the
    // measurements stay in memory and the next flush writes them.
    private bool TryReplace(string path, string? directory, Measurements measurement)
    {
        try
        {
            if (!string.IsNullOrEmpty(directory))
            {
                PrivateFolder.Ensure(directory);
            }

            MeasurementFiles.Replace(path, measurement);

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Writing {File} failed, trying again at the next flush: {Message}", Path.GetFileName(path), exception.Message);

            return false;
        }
    }

    private static string GetPath()
    {
        var fileName = $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHHmmss}.bin";

        return Path.Combine(Constants.MeasurementsFolder, fileName);
    }
}
