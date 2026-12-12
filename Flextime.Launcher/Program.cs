using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flextime.Launcher;

/// <summary>
/// Runs a console program without a console window, for the scheduled
/// tasks on Windows: <c>flextimedw.exe &lt;program&gt; [arguments...]</c>.
/// </summary>
/// <remarks>
/// A task that starts flextimed directly opens a window, in Windows
/// Terminal when that is the default terminal, every time it runs, and
/// closing listen's window ends listen.  conhost.exe --headless hides the
/// window but always exits 0 and leaves its child running when the task
/// is ended.  This launcher hides the window and does neither: it exits
/// with the program's exit code, which the task's last result and
/// RestartOnFailure read, and it puts itself and the program in a job
/// object that ends them together, so schtasks /End, which terminates
/// only the launcher, ends the program as well.
/// </remarks>
public static class Program
{
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const uint PeekMessageNoRemove = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint filterMin, uint filterMax, uint remove);

    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ErrorNotSupported;
        }

        if (args.Length == 0)
        {
            return ErrorInvalidParameter;
        }

        // A Windows program that never looks at its messages may keep the
        // busy cursor up for seconds after it starts; looking once tells
        // Windows it is ready.
        PeekMessage(out _, IntPtr.Zero, 0, 0, PeekMessageNoRemove);

        // Before the program starts, so that it and whatever it starts in
        // turn are in the job from their first instruction.
        Job.KillAllWhenLauncherEnds();

        var info = new ProcessStartInfo(args[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in args.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info)!;

            process.WaitForExit();

            return process.ExitCode;
        }
        catch (Win32Exception exception)
        {
            // Such as 2, the program is not there.
            return exception.NativeErrorCode;
        }
    }
}

internal static class Job
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    // Never closed: the handle closes as the launcher ends, however it
    // ends, and the job then ends every process in it.
    private static IntPtr handle;

    public static void KillAllWhenLauncherEnds()
    {
        handle = CreateJobObject(IntPtr.Zero, null);

        if (handle == IntPtr.Zero)
        {
            return;
        }

        var limits = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose }
        };

        // Without the limit, or without the job, the program still runs
        // without a window; only /End would then leave it running.
        if (SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            AssignProcessToJobObject(handle, GetCurrentProcess());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();
}
