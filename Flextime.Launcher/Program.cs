using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Flextime.Launcher;

/// <summary>
/// Runs a console program without a console window, for the scheduled
/// tasks on Windows: <c>flextimedw.exe [--log &lt;file&gt;] &lt;program&gt;
/// [arguments...]</c>.  With <c>--log</c>, the program reads from NUL and
/// writes its output and errors to the end of the file, as launchd has
/// sync do on macOS; see <see cref="Log"/>.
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

    public const string LogOption = "--log";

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

        string? log = null;

        if (args is [LogOption, var path, ..])
        {
            log = path;
            args = args[2..];
        }

        if (args.Length == 0 || args[0] == LogOption)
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

        // Without either, the program runs as it would without --log.
        using var input = log == null ? null : Log.OpenInput();
        using var output = log == null ? null : Log.OpenOutput(log);

        if (input != null && output != null)
        {
            info.StandardInputHandle = input;
            info.StandardOutputHandle = output;
            info.StandardErrorHandle = output;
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

/// <summary>
/// The program's standard handles with <c>--log</c>: no terminal on
/// either side, which is how flextimed tells a scheduled sync that may
/// end early without asking the server, and its output kept, where the
/// task otherwise keeps none.
/// </summary>
/// <remarks>
/// The file is opened for appending only, so that every write goes to its
/// end wherever the program thinks it is.  Over <see cref="Limit"/> it is
/// first moved to <c>.1</c>, replacing the one before, as sync's log is
/// on macOS; the task runs one sync at a time.
/// </remarks>
internal static class Log
{
    public const long Limit = 1024 * 1024;

    private const uint FileAppendData = 0x0004;
    private const uint Synchronize = 0x00100000;
    private const uint FileShareAll = 0x7; // read, write and delete
    private const uint OpenAlways = 4;
    private const uint FileAttributeNormal = 0x80;

    public static SafeFileHandle? OpenInput()
    {
        try
        {
            return File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static SafeFileHandle? OpenOutput(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

            if (new FileInfo(path) is { Exists: true, Length: > Limit })
            {
                File.Move(path, path + ".1", overwrite: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The log stays as it is, or fails to open below.
        }

        var handle = CreateFile(path, FileAppendData | Synchronize, FileShareAll, IntPtr.Zero, OpenAlways, FileAttributeNormal, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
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
