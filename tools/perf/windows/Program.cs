// The Windows resource benchmark for flextimed; see README.md.
//
//   PerfWin gen <info.json>          as flextime-bench: the synthetic history
//   PerfWin append                   as flextime-bench: one more minute
//   PerfWin measure <options>        as yourself: every step, JSON out
//
// measure starts every flextimed process as the local user flextime-bench,
// whose profile your account cannot read and which cannot read yours, with
// that user's own environment and FLEXTIME_API_URI on loopback.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PerfWin;

public static class Program
{
    public const string BenchUser = "flextime-bench";

    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["gen", var info]:
                History.Generate(690, 20261204, info);
                return 0;
            case ["append"]:
                History.AppendMinute();
                return 0;
            case ["rewrite", var count, var interval, var mode]:
                History.Rewrite(int.Parse(count), int.Parse(interval), dry: mode == "dry");
                return 0;
            case ["measure", .. var rest]:
                return new Bench(Options.Parse(rest)).Run();
            case ["watch", var minutes, var pid]:
            {
                // Read-only: every process <pid> starts, polled every 50 ms,
                // and <pid>'s own CPU over the window.
                var parent = int.Parse(pid);
                var seen = new Dictionary<(int, long), string>();
                var start = Native.Snapshot().First(p => p.Id == parent);
                var until = DateTime.Now.AddMinutes(double.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture));
                while (DateTime.Now < until)
                {
                    foreach (var p in Native.Snapshot().Where(p => p.ParentId == parent))
                        if (seen.TryAdd((p.Id, p.CreateTime), p.Name)) Console.WriteLine($"{DateTime.FromFileTime(p.CreateTime):HH:mm:ss.fff} {p.Name} {p.Id}");
                    Thread.Sleep(50);
                }
                var end = Native.Snapshot().First(p => p.Id == parent);
                var hours = double.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture) / 60;
                Console.WriteLine($"children: {seen.Count} ({string.Join(", ", seen.Values.GroupBy(v => v).Select(g => $"{g.Count()} {g.Key}"))})");
                Console.WriteLine($"listen: {(end.Cycles - start.Cycles) / Native.CycleHz / hours:F2} CPU-s/h, private {end.PrivateBytes / 1048576.0:F1} MB, threads {end.Threads}, handles {end.Handles}, writes {(end.WriteOps - start.WriteOps) / (hours * 60):F1}/min");
                return 0;
            }
            case ["arpcost", var router, var count]:
            {
                // arp.exe -a <router>, as listen starts it: output read
                // through pipes, the console inherited.
                var runs = new List<(double Cpu, double Wall, double Defender)>();
                for (var i = 0; i < int.Parse(count); i++)
                {
                    var before = Native.Snapshot().Where(p => p.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)).Sum(p => (double)p.Cycles);
                    var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "arp.exe"), ["-a", router]) { RedirectStandardOutput = true, RedirectStandardError = true };
                    using var process = Process.Start(info)!;
                    process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                    Native.QueryProcessCycleTime(process.Handle, out var cycles);
                    Native.GetProcessTimes(process.Handle, out var created, out var exited, out _, out _);
                    var after = Native.Snapshot().Where(p => p.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)).Sum(p => (double)p.Cycles);
                    runs.Add((cycles / Native.CycleHz * 1000, (exited - created) / 1e4, (after - before) / Native.CycleHz * 1000));
                    Thread.Sleep(200);
                }
                double M(IEnumerable<double> v) { var a = v.Order().ToArray(); return a[a.Length / 2]; }
                Console.WriteLine($"arp.exe x{runs.Count}: cpu {M(runs.Select(r => r.Cpu)):F1} ms, wall {M(runs.Select(r => r.Wall)):F1} ms, Defender {M(runs.Select(r => r.Defender)):F1} ms (medians)");
                return 0;
            }
            case ["selftest"]:
            {
                var me = Process.GetCurrentProcess();
                var all = Native.Snapshot();
                var s = all.Single(p => p.Id == Environment.ProcessId);
                Console.WriteLine($"snapshot: {s.Name} threads {s.Threads} handles {s.Handles} private {s.PrivateBytes / 1048576.0:F1} MB ws {s.WorkingSet / 1048576.0:F1} MB cpu {(s.UserTime + s.KernelTime) / 1e4:F0} ms switches {s.ThreadSwitches.Values.Sum(v => (long)v)} parent {s.ParentId}");
                Console.WriteLine($"process:  {me.ProcessName} threads {me.Threads.Count} handles {me.HandleCount} private {me.PrivateMemorySize64 / 1048576.0:F1} MB ws {me.WorkingSet64 / 1048576.0:F1} MB cpu {me.TotalProcessorTime.TotalMilliseconds:F0} ms");
                var d = all.Where(p => p.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)).ToList();
                Console.WriteLine($"MsMpEng: {d.Count} found, cpu {d.Sum(p => (p.UserTime + p.KernelTime) / 1e7):F0} s total, {all.Count} processes");
                return 0;
            }
            case ["table", var path]:
                Console.WriteLine(Report.Table(JsonNode.Parse(File.ReadAllText(path))!));
                return 0;
            default:
                Console.Error.WriteLine("PerfWin gen <info.json> | append | measure ... | table <result.json>");
                return 2;
        }
    }
}

public sealed record Options(string Daemon, string Launcher, string Kit, string Api, string Requests, string Shared,
    string Out, string[] Steps, int Runs, int ListenRuns, int ListenSeconds, int Warmup, int ChurnFiles, string Label, string Notes)
{
    public static Options Parse(string[] args)
    {
        var map = new Dictionary<string, string>();
        for (var i = 0; i + 1 < args.Length; i += 2) map[args[i].TrimStart('-')] = args[i + 1];
        string Get(string key, string? fallback = null) => map.TryGetValue(key, out var v) ? v : fallback ?? throw new ArgumentException($"--{key} is required");

        var api = Get("api");
        if (!Regex.IsMatch(api, @"^http://(127\.0\.0\.1|localhost|\[::1\]):\d+/?$"))
            throw new ArgumentException($"refusing: API {api} is not a loopback http URI");

        return new Options(Get("daemon"), Get("launcher"), Get("kit"), api, Get("requests"), Get("shared"), Get("out"),
            Get("steps", "startup,sync,listen").Split(','), int.Parse(Get("runs", "15")), int.Parse(Get("listen-runs", "3")),
            int.Parse(Get("listen-seconds", "180")), int.Parse(Get("warmup", "20")), int.Parse(Get("churn-files", "20000")),
            Get("label", ""), Get("notes", ""));
    }
}

public sealed class Bench(Options o)
{
    private readonly string password = Environment.GetEnvironmentVariable("BENCH_PASSWORD")
        ?? throw new InvalidOperationException("BENCH_PASSWORD is not set");

    private Dictionary<string, string> environment = new();
    private string Log => Path.Combine(o.Shared, "run", "flextimed.log");
    private readonly JsonObject steps = new();

    public int Run()
    {
        Directory.CreateDirectory(Path.Combine(o.Shared, "run"));
        environment = BenchEnvironment();

        if (environment.TryGetValue("LOCALAPPDATA", out var local) && !local.Contains(Program.BenchUser, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"refusing: the benchmark user's LOCALAPPDATA is {local}");

        environment["FLEXTIME_API_URI"] = o.Api;
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        Console.WriteLine("== synthetic history (as flextime-bench)");
        var infoPath = Path.Combine(o.Shared, "run", "history.json");
        RunAsBench([Path.Combine(o.Kit, "PerfWin.exe"), "gen", infoPath], log: Log, check: true);
        var history = JsonNode.Parse(File.ReadAllText(infoPath))!;
        Console.WriteLine($"   {history.ToJsonString()}");

        var result = new JsonObject
        {
            ["meta"] = Meta(history),
            ["steps"] = steps,
        };

        void Keep() => File.WriteAllText(o.Out, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        if (o.Steps.Contains("startup"))
        {
            foreach (var (name, cmd) in new[] { ("startup_version", "--version"), ("startup_help", "--help") })
            {
                Console.WriteLine($"== {name}");
                Direct([cmd]);
                var runs = Enumerable.Range(0, o.Runs).Select(_ => Direct([cmd])).ToList();
                steps[name] = Step(runs, ["wall_ms", "cpu_ms", "cycles_m", "peak_private_mb", "peak_working_set_mb"]);
                Console.WriteLine($"   median wall {Median(runs, "wall_ms"):F1} ms, {Median(runs, "peak_private_mb"):F1} MB private");
            }

            Keep();
        }

        if (o.Steps.Contains("sync"))
        {
            // What starting a process as the benchmark user costs by itself,
            // Defender's share included: cmd /c exit, started the same way.
            Console.WriteLine($"== control: cmd /c exit, started as the sync runs are, x{o.Runs}");
            var control = Enumerable.Range(0, o.Runs).Select(_ => Measure([Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "exit", "0"], handles: false)).ToList();
            steps["control"] = Step(control, ["wall_ms", "cpu_ms", "msmpeng_cpu_ms", "processes"]);
            Console.WriteLine($"   median Defender {Median(control, "msmpeng_cpu_ms"):F1} ms per start");

            Console.WriteLine("== first full sync");
            var first = SyncRuns(1, task: false);
            steps["sync_first"] = Step(first, SyncKeys, routes: true);
            SyncRuns(1, task: false);

            foreach (var task in new[] { false, true })
            {
                var how = task ? "_task" : "";
                Console.WriteLine($"== sync no-op{(task ? " through flextimedw --log" : "")} x{o.Runs}");
                steps[$"sync_noop{how}"] = Step(SyncRuns(o.Runs, task), SyncKeys, routes: true);
                Keep();

                Console.WriteLine($"== sync one new minute{(task ? " through flextimedw --log" : "")} x{o.Runs}");
                steps[$"sync_new_minute{how}"] = Step(SyncRuns(o.Runs, task, append: true), SyncKeys, routes: true);
                Keep();
            }

            // As every Windows sync ran before 7.28.14: through the launcher,
            // no handles, so never skipped.
            Console.WriteLine($"== sync no-op through flextimedw without --log (before 7.28.14) x{o.Runs}");
            steps["sync_noop_task_unlogged"] = Step(SyncRuns(o.Runs, task: true, logged: false), SyncKeys, routes: true);
            Keep();
        }

        if (o.Steps.Contains("defender"))
        {
            // Defender's cost of listen's minute flush, which is too small
            // to see against its background: 60 rewrites of the newest file,
            // half a second apart, against the same process only waiting.
            // Alternated, three times each.
            var real = new List<double>();
            var dry = new List<double>();

            for (var i = 0; i < 3; i++)
            {
                foreach (var mode in new[] { "dry", "real" })
                {
                    var before = Defender();
                    RunAsBench([Path.Combine(o.Kit, "PerfWin.exe"), "rewrite", "60", "500", mode], Log, check: true);
                    var ms = (Defender() - before) / Native.CycleHz * 1000;
                    (mode == "real" ? real : dry).Add(ms);
                    Console.WriteLine($"   {mode}: Defender {ms:F0} ms over 60 x 0.5 s");
                }
            }

            steps["defender_rewrite"] = new JsonObject
            {
                ["real_ms"] = new JsonArray(real.Select(v => (JsonNode)v).ToArray()),
                ["dry_ms"] = new JsonArray(dry.Select(v => (JsonNode)v).ToArray()),
                ["per_rewrite_ms"] = (Med(real) - Med(dry)) / 60,
            };
            Console.WriteLine($"   Defender per rewrite: {(Med(real) - Med(dry)) / 60:F2} ms (median real - median dry, / 60)");
            Keep();
        }

        if (o.Steps.Contains("listen"))
        {
            Console.WriteLine($"== Defender baseline: {o.ListenSeconds} s with no flextimed running");
            var baseline = Window(null, o.ListenSeconds);
            steps["defender_baseline"] = new JsonObject { ["msmpeng_cpu_s_per_hour"] = baseline["msmpeng_cpu_s_per_hour"]!.Num() };

            var idle = new List<JsonObject>();
            var churn = new List<JsonObject>();

            for (var i = 0; i < o.ListenRuns; i++)
            {
                Console.WriteLine($"== listen {i + 1}/{o.ListenRuns}: {o.Warmup} s warm-up, {o.ListenSeconds} s idle, {o.ListenSeconds} s file churn");
                var count = Requests().Count;
                using var listen = Start([o.Daemon, "listen", "--time-zone", "Europe/Stockholm"]);

                try
                {
                    Thread.Sleep(TimeSpan.FromSeconds(o.Warmup));
                    if (Native.WaitForSingleObject(listen.Process, 0) == 0) throw new InvalidOperationException($"listen exited early; see {Log}");
                    var a = Window(listen, o.ListenSeconds);
                    var b = Window(listen, o.ListenSeconds, churn: true);
                    var made = Requests().Count - count;
                    a["requests"] = made;
                    b["requests"] = made;
                    idle.Add(a);
                    churn.Add(b);
                    Console.WriteLine($"   idle: {a["cpu_s_per_hour"]!.Num():F2} CPU-s/h, {a["context_switches_per_min"]!.Num():F1} switches/min, {a["private_mb"]!.Num():F1} MB private, " +
                                      $"{a["threads"]} threads, {a["handles"]} handles; MsMpEng {a["msmpeng_cpu_s_per_hour"]!.Num():F2} CPU-s/h");
                    Console.WriteLine($"   churn: {b["cpu_s_per_hour"]!.Num():F2} CPU-s/h, {b["context_switches_per_min"]!.Num():F1} switches/min, {b["files_written"]} files");
                }
                finally
                {
                    Native.TerminateJobObject(listen.Job, 0);
                    Native.WaitForSingleObject(listen.Process, 10000);
                }
            }

            steps["listen_idle"] = Step(idle, ListenKeys);
            steps["listen_churn"] = Step(churn, ListenKeys);
            steps["listen_churn"]!["cpu_delta_s_per_hour"] = Med(idle.Zip(churn, (a, b) => b["cpu_s_per_hour"]!.Num() - a["cpu_s_per_hour"]!.Num()));
            Keep();
        }

        Keep();
        Console.WriteLine($"wrote {o.Out}");
        Console.WriteLine();
        Console.WriteLine(Report.Table(result));
        return 0;
    }

    private static readonly string[] SyncKeys = ["cpu_ms", "wall_ms", "cycles_m", "peak_private_mb", "peak_working_set_mb", "requests",
        "processes", "job_cpu_ms", "job_peak_private_mb", "write_ops", "msmpeng_cpu_ms"];

    private static readonly string[] ListenKeys = ["cpu_s_per_hour", "cycles_m_per_min", "context_switches_per_min", "private_mb",
        "working_set_mb", "threads", "handles", "write_ops_per_min", "msmpeng_cpu_s_per_hour"];

    // ------------------------------------------------------------ processes

    private Dictionary<string, string> BenchEnvironment()
    {
        // The user's own environment: started with none given, a process
        // gets the one made from the user's profile.
        var dump = Path.Combine(o.Shared, "run", "bench-env.txt");
        File.Delete(dump);
        if (dump.Contains(' ')) throw new InvalidOperationException($"{dump} has a space, which cmd's redirection below cannot take");

        // cmd does not read backslash-escaped quotes: no argument here is quoted.
        using (var p = Native.Start(Program.BenchUser, password, [Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", "set", ">", dump], null, null, o.Shared))
        {
            Native.WaitForSingleObject(p.Process, 30000);
            Native.GetExitCodeProcess(p.Process, out var code);
            if (code != 0 || !File.Exists(dump)) throw new InvalidOperationException($"reading the benchmark user's environment failed ({code})");
        }

        return File.ReadAllLines(dump).Select(line => line.Split('=', 2)).Where(p => p.Length == 2 && p[0].Length > 0)
            .ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
    }

    private BenchProcess Start(IReadOnlyList<string> args, bool handles = true) =>
        Native.Start(Program.BenchUser, password, args, environment, handles ? Log : null, o.Shared);

    private void RunAsBench(IReadOnlyList<string> args, string log, bool check)
    {
        using var p = Native.Start(Program.BenchUser, password, args, environment, log, o.Shared);
        Native.WaitForSingleObject(p.Process, 600000);
        Native.GetExitCodeProcess(p.Process, out var code);
        if (check && code != 0) throw new InvalidOperationException($"{string.Join(' ', args)} exited {code}; see {log}");
    }

    /// <summary>One process from start to exit, measured through its handle and its job.</summary>
    private JsonObject Measure(IReadOnlyList<string> args, bool handles = true)
    {
        var before = Defender();
        using var p = Start(args, handles);
        var members = new Dictionary<int, IntPtr>();

        // Every process that joins the job is opened as it appears, to read
        // its cycles once it has ended.
        while (Native.WaitForSingleObject(p.Process, 1) != 0) Native.OpenMembers(p.Job, members);

        // What the program started (conhost, flextimed under the launcher)
        // may end a moment later.
        for (var i = 0; i < 100 && Native.Accounting(p.Job).ActiveProcesses > 0; i++) Thread.Sleep(10);

        double jobCycles = 0;
        var unopened = 0;

        foreach (var (_, handle) in members)
        {
            if (handle != IntPtr.Zero && Native.QueryProcessCycleTime(handle, out var c)) jobCycles += c; else unopened++;
            if (handle != IntPtr.Zero) Native.CloseHandle(handle);
        }

        double wall;

        Native.GetExitCodeProcess(p.Process, out var code);
        Native.GetProcessTimes(p.Process, out var created, out var exited, out var kernel, out var user);

        // From the process's own creation to its exit: the logon that
        // starting it as another user costs (about 100 ms) is not its own.
        // Under the launcher, the launcher's, which waits for flextimed.
        wall = (exited - created) / 1e4;
        Native.QueryProcessCycleTime(p.Process, out var cycles);
        var memory = Native.Memory(p.Process);
        var job = Native.Accounting(p.Job);
        var (peakProcess, _) = Native.PeakMemory(p.Job);
        var after = Defender();

        return new JsonObject
        {
            ["exit"] = code,
            ["wall_ms"] = wall,
            ["cpu_ms"] = cycles / Native.CycleHz * 1000, // exact; the times below are in 15.6 ms ticks
            ["user_ms"] = user / 1e4,
            ["sys_ms"] = kernel / 1e4,
            ["cycles_m"] = cycles / 1e6,
            ["peak_working_set_mb"] = memory.PeakWorkingSetSize / 1048576.0,
            ["peak_private_mb"] = memory.PeakPagefileUsage / 1048576.0,
            ["processes"] = job.TotalProcesses,
            ["job_cpu_ms"] = jobCycles / Native.CycleHz * 1000,
            ["job_cpu_ms_ticks"] = (job.TotalKernelTime + job.TotalUserTime) / 1e4,
            ["processes_seen"] = members.Count,
            ["processes_unread"] = unopened,
            ["job_peak_private_mb"] = peakProcess / 1048576.0,
            ["write_ops"] = job.WriteOperationCount,
            ["msmpeng_cpu_ms"] = (after - before) / Native.CycleHz * 1000,
        };
    }

    private JsonObject Direct(IReadOnlyList<string> args) => Measure([o.Daemon, .. args]);

    private List<JsonObject> SyncRuns(int n, bool task, bool append = false, bool logged = true)
    {
        var runs = new List<JsonObject>();
        var syncLog = Path.Combine(o.Shared, "run", "sync.log");

        for (var i = 0; i < n; i++)
        {
            if (append) RunAsBench([Path.Combine(o.Kit, "PerfWin.exe"), "append"], Log, check: true);
            var count = Requests().Count;

            // As the task runs it: the launcher, with --log and no handles of
            // its own; or flextimed itself with NUL in and a log out, as
            // launchd runs it on macOS.
            IReadOnlyList<string> args = !task ? [o.Daemon, "sync", "--once"]
                : logged ? [o.Launcher, "--log", syncLog, o.Daemon, "sync", "--once"]
                : [o.Launcher, o.Daemon, "sync", "--once"];

            var r = Measure(args, handles: !task);
            Thread.Sleep(250); // the fake API logs a request within 50 ms
            var requests = Requests().Skip(count).ToList();
            r["requests"] = requests.Count;
            r["routes"] = new JsonArray(requests.Select(Route).Order(StringComparer.Ordinal).Select(s => (JsonNode)s).ToArray());
            runs.Add(r);
            Console.WriteLine($"   sync {i + 1}/{n}: cpu {r["cpu_ms"]!.Num():F0} ms (job {r["job_cpu_ms"]!.Num():F0}), wall {r["wall_ms"]!.Num():F0} ms, " +
                              $"{r["peak_private_mb"]!.Num():F1} MB, {r["processes"]} processes, {r["requests"]} requests, exit {r["exit"]}");
        }

        return runs;
    }

    // ------------------------------------------------------------ listen

    private JsonObject Window(BenchProcess? listen, int seconds, bool churn = false)
    {
        Native.ProcessSnapshot? Find(List<Native.ProcessSnapshot> all) =>
            listen == null ? null : all.FirstOrDefault(p => p.Id == listen.Id);

        var s0 = Native.Snapshot();
        var t0 = Stopwatch.StartNew();
        var written = 0;

        if (churn)
        {
            var folder = Path.Combine(Path.GetTempPath(), "flextime-perf-churn");
            var batches = seconds * 4;
            var per = Math.Max(1, o.ChurnFiles / batches);

            for (var b = 0; b < batches; b++)
            {
                var sub = Directory.CreateDirectory(Path.Combine(folder, $"{b:0000}")).FullName;
                for (var i = 0; i < per; i++, written++) File.WriteAllText(Path.Combine(sub, $"{i}.txt"), new string('x', 64));
                var delay = TimeSpan.FromSeconds((b + 1) * (double)seconds / batches) - t0.Elapsed;
                if (delay > TimeSpan.Zero) Thread.Sleep(delay);
            }

            Directory.Delete(folder, recursive: true);
        }
        else
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }

        var s1 = Native.Snapshot();
        var elapsed = t0.Elapsed.TotalSeconds;
        var perHour = 3600 / elapsed;
        var perMin = 60 / elapsed;
        var result = new JsonObject
        {
            ["seconds"] = elapsed,
            ["msmpeng_cpu_s_per_hour"] = (DefenderCycles(s1) - DefenderCycles(s0)) / Native.CycleHz * perHour,
        };

        if (Find(s0) is { } x && Find(s1) is { } y)
        {
            result["cpu_s_per_hour"] = (y.Cycles - x.Cycles) / Native.CycleHz * perHour;
            result["cycles_m_per_min"] = (y.Cycles - x.Cycles) / 1e6 * perMin;
            result["context_switches_per_min"] = y.ThreadSwitches.Sum(t => (double)t.Value - (x.ThreadSwitches.TryGetValue(t.Key, out var was) ? was : 0)) * perMin;
            result["write_ops_per_min"] = (double)(y.WriteOps - x.WriteOps) * perMin;
            result["private_mb"] = y.PrivateBytes / 1048576.0;
            result["working_set_mb"] = y.WorkingSet / 1048576.0;
            result["threads"] = y.Threads;
            result["handles"] = y.Handles;
            result["files_written"] = written;
            // Children listen started meanwhile (arp.exe, conhost).
            result["children"] = s1.Count(p => p.ParentId == listen!.Id);
        }

        return result;
    }

    // ------------------------------------------------------------ Defender

    // Cycles rather than times, which come in 15.6 ms ticks.
    private static double DefenderCycles(List<Native.ProcessSnapshot> all) =>
        all.Where(p => p.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)).Sum(p => (double)p.Cycles);

    private static double Defender() => DefenderCycles(Native.Snapshot());

    // ------------------------------------------------------------ requests

    private List<JsonNode> Requests()
    {
        try
        {
            using var stream = new FileStream(o.Requests, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    private static string Route(JsonNode q)
    {
        var path = q["path"]!.GetValue<string>().Replace(History.ComputerId, "{id}");
        var query = Regex.Replace(q["query"]?.GetValue<string>() ?? "", @"since=[\d-]+", "since=…");
        return $"{q["method"]} {path}{query}";
    }

    // ------------------------------------------------------------ statistics

    private static double Med(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        return v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static double P90(IReadOnlyList<double> values)
    {
        var v = values.Order().ToArray();
        if (v.Length < 2) return v[0];
        var pos = 0.9 * (v.Length - 1);
        var lo = (int)Math.Floor(pos);
        return v[lo] + (v[Math.Min(lo + 1, v.Length - 1)] - v[lo]) * (pos - lo);
    }

    private static double Median(List<JsonObject> runs, string key) => Med(runs.Select(r => r[key]!.Num()));

    private static JsonObject Step(List<JsonObject> runs, string[] keys, bool routes = false)
    {
        var summary = new JsonObject();

        foreach (var key in keys)
        {
            var values = runs.Where(r => r[key] != null).Select(r => r[key]!.Num()).ToList();
            if (values.Count == 0) continue;
            summary[key] = new JsonObject { ["median"] = Med(values), ["p90"] = P90(values), ["min"] = values.Min(), ["max"] = values.Max() };
        }

        var step = new JsonObject { ["runs"] = new JsonArray(runs.Select(r => (JsonNode)r.DeepClone()).ToArray()), ["summary"] = summary };

        if (routes)
        {
            var names = runs.SelectMany(r => r["routes"]!.AsArray().Select(x => x!.GetValue<string>())).Distinct().Order();
            step["route_counts"] = new JsonObject(names.Select(n => KeyValuePair.Create(n, (JsonNode?)Med(runs.Select(r =>
                (double)r["routes"]!.AsArray().Count(x => x!.GetValue<string>() == n))))));
        }

        return step;
    }

    private JsonObject Meta(JsonNode history)
    {
        return new JsonObject
        {
            ["date"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssK"),
            ["label"] = o.Label,
            ["notes"] = o.Notes,
            ["version"] = FileVersionInfo.GetVersionInfo(o.Daemon).ProductVersion,
            ["launcher_version"] = FileVersionInfo.GetVersionInfo(o.Launcher).ProductVersion,
            ["binary_bytes"] = new FileInfo(o.Daemon).Length,
            ["launcher_bytes"] = new FileInfo(o.Launcher).Length,
            ["os"] = Environment.OSVersion.VersionString,
            ["cpu"] = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            ["cores"] = Environment.ProcessorCount,
            ["power"] = Native.OnMains() ? "mains" : "battery",
            ["history"] = history.DeepClone(),
            ["runs"] = o.Runs,
            ["listen_runs"] = o.ListenRuns,
            ["listen_seconds"] = o.ListenSeconds,
        };
    }
}
