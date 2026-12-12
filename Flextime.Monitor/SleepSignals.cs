namespace Flextime.Monitor;

/// <summary>
/// Which of Windows' power notifications measure before sleep: the
/// display turning off, and the suspend, unless the display already
/// measured since it last came on.
/// </summary>
/// <remarks>
/// On a Modern Standby (S0ix) laptop the suspend notification comes only
/// at the end of standby's first phases, minutes after the lid, or never;
/// the display turns off at once.  On an S3 laptop the suspend comes at
/// once, sometimes after the display.  Either way one measurement, at the
/// first of them.  A display that turns off on its idle timeout measures
/// too, which records nothing: there was no input.
/// Called from the system's callback threads, so it locks.
/// </remarks>
public sealed class SleepSignals
{
    // GUID_CONSOLE_DISPLAY_STATE's values.
    public const uint DisplayOff = 0;
    public const uint DisplayOn = 1;
    public const uint DisplayDimmed = 2;

    private readonly Lock gate = new();
    private bool initialSeen;
    private bool measuredSinceDisplayOn;

    /// <summary>
    /// Whether the display state <paramref name="state"/> measures.  The
    /// first one is the state when the watch registered, which Windows
    /// sends at once; it says nothing about a sleep.
    /// </summary>
    public bool OnDisplayState(uint state)
    {
        lock (gate)
        {
            if (!initialSeen)
            {
                initialSeen = true;
                return false;
            }

            switch (state)
            {
                case DisplayOn:
                    measuredSinceDisplayOn = false;
                    return false;

                case DisplayOff when !measuredSinceDisplayOn:
                    measuredSinceDisplayOn = true;
                    return true;

                default:
                    return false;
            }
        }
    }

    /// <summary>Whether a suspend measures.</summary>
    public bool OnSuspend()
    {
        lock (gate)
        {
            if (measuredSinceDisplayOn)
            {
                return false;
            }

            // Until the display comes on after the wake, as it does.
            measuredSinceDisplayOn = true;
            return true;
        }
    }

    /// <summary>
    /// A resume: the next suspend measures again, even if the display
    /// never said it came on.
    /// </summary>
    public void OnResume()
    {
        lock (gate)
        {
            measuredSinceDisplayOn = false;
        }
    }
}
