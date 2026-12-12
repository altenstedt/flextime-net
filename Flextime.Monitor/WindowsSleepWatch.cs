using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace Flextime.Monitor;

/// <summary>
/// The power notifications on Windows: the suspend, and the display
/// turning off, which on a Modern Standby laptop is the first sign of a
/// sleep; <see cref="SleepSignals"/> decides which measure.  Windows waits
/// for a suspend callback to return, for about two seconds, and this
/// returns within <see cref="SleepWatch.Hold"/>.
/// </summary>
/// <remarks>
/// https://learn.microsoft.com/windows/win32/api/powerbase/nf-powerbase-powerregistersuspendresumenotification
/// Callbacks, not window messages: listen has no window or message loop.
/// Needs no rights.  Both registrations share one callback and one
/// DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS, which stay in native memory while
/// registered.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsSleepWatch : IAsyncDisposable
{
    private const uint DeviceNotifyCallback = 2;

    // WM_POWERBROADCAST's event types.
    private const uint PbtApmSuspend = 0x4;
    private const uint PbtApmResumeSuspend = 0x7;
    private const uint PbtApmResumeAutomatic = 0x12;
    private const uint PbtPowerSettingChange = 0x8013;

    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private readonly Func<Task> beforeSleep;
    private readonly ILogger logger;
    private readonly SleepSignals signals = new();

    private SubscribeParameters* parameters;
    private IntPtr suspendHandle;
    private IntPtr displayHandle;
    private GCHandle self;

    private WindowsSleepWatch(Func<Task> beforeSleep, ILogger logger)
    {
        this.beforeSleep = beforeSleep;
        this.logger = logger;
    }

    public static WindowsSleepWatch? Start(Func<Task> beforeSleep, ILogger logger)
    {
        var watch = new WindowsSleepWatch(beforeSleep, logger);

        watch.self = GCHandle.Alloc(watch);
        watch.parameters = (SubscribeParameters*)NativeMemory.Alloc((nuint)sizeof(SubscribeParameters));
        watch.parameters->Callback = &OnPower;
        watch.parameters->Context = GCHandle.ToIntPtr(watch.self);

        var result = PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, (IntPtr)watch.parameters, out watch.suspendHandle);

        if (result != 0)
        {
            NativeMemory.Free(watch.parameters);
            watch.self.Free();
            logger.LogWarning("Registering for sleep notifications failed ({Result}); measuring as before.", result);
            return null;
        }

        var guid = ConsoleDisplayState;
        result = PowerSettingRegisterNotification(&guid, DeviceNotifyCallback, (IntPtr)watch.parameters, out watch.displayHandle);

        if (result != 0)
        {
            // The suspend alone still measures on an S3 laptop.
            watch.displayHandle = IntPtr.Zero;
            logger.LogWarning("Registering for the display state failed ({Result}); measuring at suspend only.", result);
        }

        logger.LogInformation(ModernStandby() switch
        {
            true => "Watching for sleep; this computer uses Modern Standby, so the display turning off measures.",
            false => "Watching for sleep.",
            null => "Watching for sleep; whether this computer uses Modern Standby is unknown.",
        });

        return watch;
    }

    [UnmanagedCallersOnly]
    private static uint OnPower(IntPtr context, uint type, IntPtr setting)
    {
        // An exception that leaves an unmanaged callback ends the process.
        try
        {
            if (GCHandle.FromIntPtr(context).Target is not WindowsSleepWatch watch)
            {
                return 0;
            }

            var display = type == PbtPowerSettingChange ? DisplayState(setting) : null;

            var measure = type switch
            {
                PbtApmSuspend => watch.signals.OnSuspend(),
                PbtApmResumeSuspend or PbtApmResumeAutomatic => Resumed(watch.signals),
                PbtPowerSettingChange when display is { } state => watch.signals.OnDisplayState(state),
                _ => false,
            };

            // What a Modern Standby laptop sends, and when, varies.
            watch.logger.LogDebug("Power event 0x{Type:x}, display {Display}: {Action}.",
                type, display?.ToString() ?? "-", measure ? "measure" : "no measurement");

            if (measure)
            {
                // Blocks this callback, and with it the suspend, for at
                // most the hold.
                SleepWatch.Run(watch.beforeSleep, watch.logger).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // Nothing to log with safely here; returning lets the sleep go on.
        }

        return 0;
    }

    private static bool Resumed(SleepSignals signals)
    {
        signals.OnResume();
        return false;
    }

    /// <summary>
    /// The display state in a POWERBROADCAST_SETTING for
    /// GUID_CONSOLE_DISPLAY_STATE: the GUID, a ULONG length, then a ULONG.
    /// </summary>
    private static uint? DisplayState(IntPtr setting)
    {
        if (setting == IntPtr.Zero)
        {
            return null;
        }

        var broadcast = (PowerBroadcastSetting*)setting;

        return broadcast->PowerSetting == ConsoleDisplayState && broadcast->DataLength >= sizeof(uint)
            ? broadcast->Data
            : null;
    }

    /// <summary>
    /// Whether the firmware offers Modern Standby (AoAc in
    /// SYSTEM_POWER_CAPABILITIES), or null when it cannot be read.
    /// </summary>
    public static bool? ModernStandby()
    {
        var capabilities = stackalloc byte[SystemPowerCapabilitiesSize];

        return CallNtPowerInformation(SystemPowerCapabilities, IntPtr.Zero, 0, (IntPtr)capabilities, SystemPowerCapabilitiesSize) == 0
            ? capabilities[AoAcOffset] != 0
            : null;
    }

    public ValueTask DisposeAsync()
    {
        if (suspendHandle != IntPtr.Zero)
        {
            if (displayHandle != IntPtr.Zero)
            {
                PowerSettingUnregisterNotification(displayHandle);
                displayHandle = IntPtr.Zero;
            }

            PowerUnregisterSuspendResumeNotification(suspendHandle);
            suspendHandle = IntPtr.Zero;

            // Unregistered, so no callback reads them any more.  The
            // handle is kept, as on macOS: listen ends soon after.
            NativeMemory.Free(parameters);
            parameters = null;
        }

        return ValueTask.CompletedTask;
    }

    // POWER_INFORMATION_LEVEL SystemPowerCapabilities, and the AoAc
    // BOOLEAN's place in SYSTEM_POWER_CAPABILITIES (winnt.h), 76 bytes.
    private const int SystemPowerCapabilities = 4;
    public const int SystemPowerCapabilitiesSize = 76;
    public const int AoAcOffset = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public delegate* unmanaged<IntPtr, uint, IntPtr, uint> Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public uint Data;
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSettingRegisterNotification(Guid* settingGuid, uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern int CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength, IntPtr outputBuffer, uint outputBufferLength);
}
