using System.Runtime.InteropServices;

namespace Flextime.Monitor;

public static class LastInputInfo {
    /// <summary>
    /// Milliseconds since the last input, or null when Windows cannot
    /// tell.
    /// </summary>
    public static uint? GetIdleTimeSinceLastInputInMilliSeconds()
    {
        var lastInputInfo = new LASTINPUTINFO();
        lastInputInfo.cbSize = (uint)Marshal.SizeOf(lastInputInfo);

        if (!GetLastInputInfo(ref lastInputInfo))
        {
            return null;
        }

        // dwTime is a GetTickCount value, which counts time asleep.  Not
        // Environment.TickCount: on .NET 11 it leaves sleep out, so after
        // days asleep every minute read as weeks idle.
        return Elapsed(GetTickCount(), lastInputInfo.dwTime);
    }

    /// <summary>
    /// Milliseconds from <paramref name="lastInput"/> to
    /// <paramref name="tickCount"/>.  Both are the same 32-bit tick
    /// counter, which wraps after 49.7 days; unsigned wrap-around
    /// subtraction is right across it.  It cannot tell an idle of 49.7
    /// days or more, sleep included, from a short one: dwTime has only
    /// 32 bits.
    /// </summary>
    public static uint Elapsed(uint tickCount, uint lastInput) => unchecked(tickCount - lastInput);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("Kernel32.dll")]
    private static extern uint GetTickCount();

    [StructLayout(LayoutKind.Sequential)]
    internal struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }
}
