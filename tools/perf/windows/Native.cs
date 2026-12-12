using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PerfWin;

/// <summary>A process started as the benchmark user, suspended, in a job of its own.</summary>
public sealed class BenchProcess : IDisposable
{
    public IntPtr Process;
    public IntPtr Job;
    public int Id;

    public void Dispose()
    {
        Native.CloseHandle(Process);
        Native.CloseHandle(Job);
    }
}

public static unsafe class Native
{
    // ------------------------------------------------------------ start as user

    private const uint LogonWithProfile = 1;
    private const uint CreateSuspended = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint StartfUseStdHandles = 0x100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithLogonW(string user, string domain, string password, uint logonFlags,
        string? application, StringBuilder commandLine, uint creationFlags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInformation info);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int cls, void* info, int length, IntPtr returned);

    public static string Quote(IEnumerable<string> args) => string.Join(' ', args.Select(QuoteOne));

    private static string QuoteOne(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"'))
        {
            return arg;
        }

        var sb = new StringBuilder("\"");
        var slashes = 0;

        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            sb.Append('\\', slashes).Append(c);
            slashes = 0;
        }

        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>
    /// Starts <paramref name="args"/> as the benchmark user, with that
    /// user's own environment plus <paramref name="extra"/>, standard input
    /// from NUL and output appended to <paramref name="log"/> (both null:
    /// no handles given), suspended, put in a new job, then resumed.
    /// </summary>
    public static BenchProcess Start(string user, string password, IReadOnlyList<string> args,
        IDictionary<string, string>? environment, string? log, string directory)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();

        var security = new SecurityAttributes { nLength = Marshal.SizeOf<SecurityAttributes>(), bInheritHandle = 1 };
        SafeFileHandle? input = null, output = null;
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };

        if (log != null)
        {
            input = CreateFile("NUL", 0x80000000, 3, ref security, 3, 0, IntPtr.Zero);
            output = CreateFile(log, 0x0004 | 0x00100000, 7, ref security, 4, 0x80, IntPtr.Zero); // append, open always
            if (input.IsInvalid || output.IsInvalid) throw new Win32Exception();
            startup.dwFlags = StartfUseStdHandles;
            startup.hStdInput = input.DangerousGetHandle();
            startup.hStdOutput = output.DangerousGetHandle();
            startup.hStdError = output.DangerousGetHandle();
        }

        var block = IntPtr.Zero;

        try
        {
            if (environment != null)
            {
                var text = string.Concat(environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => $"{e.Key}={e.Value}\0")) + "\0";
                block = Marshal.StringToHGlobalUni(text);
            }

            var commandLine = new StringBuilder(Quote(args));

            if (!CreateProcessWithLogonW(user, ".", password, LogonWithProfile, null, commandLine,
                    CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow, block, directory, ref startup, out var info))
            {
                throw new Win32Exception();
            }

            if (!AssignProcessToJobObject(job, info.hProcess))
            {
                var error = new Win32Exception();
                TerminateProcess(info.hProcess, 1);
                throw error;
            }

            ResumeThread(info.hThread);
            CloseHandle(info.hThread);

            return new BenchProcess { Process = info.hProcess, Job = job, Id = info.dwProcessId };
        }
        finally
        {
            if (block != IntPtr.Zero) Marshal.FreeHGlobal(block);
            input?.Dispose();
            output?.Dispose();
        }
    }

    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);

    // ------------------------------------------------------------ job accounting

    [StructLayout(LayoutKind.Sequential)]
    public struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong Io1, Io2, Io3, Io4, Io5, Io6;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    public static JobAccounting Accounting(IntPtr job)
    {
        JobAccounting info;
        if (!QueryInformationJobObject(job, 8, &info, sizeof(JobAccounting), IntPtr.Zero)) throw new Win32Exception();
        return info;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int id);

    /// <summary>
    /// Opens every process now in the job that is not yet in
    /// <paramref name="open"/>, so that its cycles can be read after it
    /// has ended: the job counts CPU only in 15.6 ms ticks.  A process
    /// that cannot be opened is kept as a zero handle.
    /// </summary>
    public static void OpenMembers(IntPtr job, Dictionary<int, IntPtr> open)
    {
        var buffer = stackalloc byte[8 + 64 * 8];
        if (!QueryInformationJobObject(job, 3, buffer, 8 + 64 * 8, IntPtr.Zero)) return;
        var count = *(uint*)(buffer + 4);

        for (var i = 0; i < count; i++)
        {
            var id = (int)*(ulong*)(buffer + 8 + i * 8);
            if (open.ContainsKey(id)) continue;
            open[id] = OpenProcess(0x1000, false, id); // PROCESS_QUERY_LIMITED_INFORMATION
        }
    }

    /// <summary>The largest commit (private bytes) any process in the job reached, and the job's.</summary>
    public static (ulong Process, ulong Job) PeakMemory(IntPtr job)
    {
        ExtendedLimits info;
        if (!QueryInformationJobObject(job, 9, &info, sizeof(ExtendedLimits), IntPtr.Zero)) throw new Win32Exception();
        return (info.PeakProcessMemoryUsed, info.PeakJobMemoryUsed);
    }

    // ------------------------------------------------------------ one process

    [DllImport("kernel32.dll")] public static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
    [DllImport("kernel32.dll")] public static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern bool GetProcessHandleCount(IntPtr process, out uint count);

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryCounters
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("psapi.dll", EntryPoint = "GetProcessMemoryInfo")] private static extern bool GetProcessMemoryInfo(IntPtr process, out MemoryCounters counters, uint size);

    public static MemoryCounters Memory(IntPtr process)
    {
        GetProcessMemoryInfo(process, out var counters, (uint)Marshal.SizeOf<MemoryCounters>());
        return counters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    public static bool OnMains() => GetSystemPowerStatus(out var s) && s.AcLineStatus == 1;

    /// <summary>
    /// The rate the cycle counts tick at: QueryProcessCycleTime and the
    /// process snapshot count cycles of the invariant time-stamp counter,
    /// which runs at the processor's base clock, as the registry gives it.
    /// </summary>
    public static readonly double CycleHz =
        Convert.ToDouble(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", 0)) * 1e6;

    // ------------------------------------------------------------ every process

    public sealed record ProcessSnapshot(int Id, int ParentId, string Name, uint Threads, uint Handles, ulong Cycles,
        long UserTime, long KernelTime, ulong WorkingSet, ulong PrivateBytes, Dictionary<long, uint> ThreadSwitches, ulong ReadOps, ulong WriteOps, long CreateTime);

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, void* buffer, int length, out int returned);

    /// <summary>
    /// Every process, protected ones (MsMpEng) included, with the sum of
    /// its threads' context switches: SystemProcessInformation, which needs
    /// no privilege.  x64 layout.
    /// </summary>
    public static List<ProcessSnapshot> Snapshot()
    {
        var length = 1 << 20;

        while (true)
        {
            var buffer = new byte[length];

            fixed (byte* p = buffer)
            {
                var status = NtQuerySystemInformation(5, p, length, out var returned);

                if (status == unchecked((int)0xC0000004)) // length mismatch
                {
                    length = Math.Max(length * 2, returned + 65536);
                    continue;
                }

                if (status != 0) throw new Win32Exception($"NtQuerySystemInformation 0x{status:X8}");

                var result = new List<ProcessSnapshot>();
                var offset = 0;

                while (true)
                {
                    var e = p + offset;
                    var next = *(uint*)e;
                    var threads = *(uint*)(e + 4);
                    var cycles = *(ulong*)(e + 24);
                    var create = *(long*)(e + 32);
                    var user = *(long*)(e + 40);
                    var kernel = *(long*)(e + 48);
                    var nameLength = *(ushort*)(e + 56);
                    var nameBuffer = *(IntPtr*)(e + 64);
                    var name = nameBuffer == IntPtr.Zero ? "Idle" : new string((char*)nameBuffer, 0, nameLength / 2);
                    var id = (int)*(long*)(e + 80);
                    var parent = (int)*(long*)(e + 88);
                    var handles = *(uint*)(e + 96);
                    var workingSet = *(ulong*)(e + 144);
                    var privateBytes = *(ulong*)(e + 200);
                    var readOps = *(ulong*)(e + 208);
                    var writeOps = *(ulong*)(e + 216);
                    // Per thread, by id: a thread that ends between two
                    // snapshots takes its count with it.
                    var switches = new Dictionary<long, uint>();

                    for (var t = 0; t < threads; t++)
                    {
                        var thread = e + 256 + t * 80;
                        switches[*(long*)(thread + 56)] = *(uint*)(thread + 64);
                    }

                    result.Add(new ProcessSnapshot(id, parent, name, threads, handles, cycles, user, kernel, workingSet,
                        privateBytes, switches, readOps, writeOps, create));

                    if (next == 0) break;
                    offset += (int)next;
                }

                return result;
            }
        }
    }
}
