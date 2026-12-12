using System.Text;
using System.Text.Json.Nodes;

namespace PerfWin;

/// <summary>The table, in the shape of RESULTS.md, rows named as on macOS where the measure is the same.</summary>
public static class Report
{
    private static readonly (string Step, string Key, string Label, int Digits)[] Rows =
    [
        ("startup_version", "wall_ms", "`--version` wall ms", 1),
        ("startup_version", "peak_private_mb", "`--version` peak private MB", 1),
        ("startup_version", "cycles_m", "`--version` cycles (M)", 0),
        ("startup_help", "wall_ms", "`--help` wall ms", 1),
        ("startup_help", "peak_private_mb", "`--help` peak private MB", 1),
        ("sync_noop", "cpu_ms", "sync no-op CPU ms", 1),
        ("sync_noop", "wall_ms", "sync no-op wall ms", 0),
        ("sync_noop", "peak_private_mb", "sync no-op peak private MB", 1),
        ("sync_noop", "peak_working_set_mb", "sync no-op peak working set MB", 1),
        ("sync_noop", "cycles_m", "sync no-op cycles (M)", 0),
        ("sync_noop", "requests", "sync no-op requests", 0),
        ("sync_new_minute", "cpu_ms", "sync new minute CPU ms", 1),
        ("sync_new_minute", "wall_ms", "sync new minute wall ms", 0),
        ("sync_new_minute", "peak_private_mb", "sync new minute peak private MB", 1),
        ("sync_new_minute", "cycles_m", "sync new minute cycles (M)", 0),
        ("sync_new_minute", "requests", "sync new minute requests", 0),
        ("sync_noop_task", "job_cpu_ms", "task sync no-op CPU ms, all processes", 1),
        ("sync_noop_task", "wall_ms", "task sync no-op wall ms", 0),
        ("sync_noop_task", "processes", "task sync no-op processes per run", 0),
        ("sync_noop_task", "job_peak_private_mb", "task sync no-op peak private MB (largest process)", 1),
        ("sync_noop_task", "requests", "task sync no-op requests", 0),
        ("sync_noop_task", "msmpeng_cpu_ms", "task sync no-op Defender CPU ms", 1),
        ("sync_new_minute_task", "job_cpu_ms", "task sync new minute CPU ms, all processes", 1),
        ("sync_new_minute_task", "wall_ms", "task sync new minute wall ms", 0),
        ("sync_new_minute_task", "processes", "task sync new minute processes per run", 0),
        ("sync_new_minute_task", "msmpeng_cpu_ms", "task sync new minute Defender CPU ms", 1),
        ("sync_noop_task_unlogged", "job_cpu_ms", "before 7.28.14: task sync no-op CPU ms, all processes", 1),
        ("sync_noop_task_unlogged", "wall_ms", "before 7.28.14: task sync no-op wall ms", 0),
        ("sync_noop_task_unlogged", "requests", "before 7.28.14: task sync no-op requests", 0),
        ("listen_idle", "cpu_s_per_hour", "listen idle CPU-s/hour", 2),
        ("listen_idle", "context_switches_per_min", "listen idle context switches/min", 1),
        ("listen_idle", "cycles_m_per_min", "listen idle cycles (M)/min", 1),
        ("listen_idle", "private_mb", "listen private MB", 1),
        ("listen_idle", "working_set_mb", "listen working set MB", 1),
        ("listen_idle", "threads", "listen threads", 0),
        ("listen_idle", "handles", "listen handles", 0),
        ("listen_idle", "write_ops_per_min", "listen idle write operations/min", 1),
        ("listen_churn", "cpu_s_per_hour", "listen under file churn CPU-s/hour", 2),
        ("listen_churn", "context_switches_per_min", "listen under churn context switches/min", 1),
        ("listen_idle", "msmpeng_cpu_s_per_hour", "Defender CPU-s/hour while listen idles", 2),
    ];

    public static string Table(JsonNode result)
    {
        var meta = result["meta"]!;
        var steps = result["steps"]!;
        var sb = new StringBuilder();
        sb.AppendLine($"Medians (p90 in brackets) of {meta["runs"]} runs for startup and sync, {meta["listen_runs"]} for listen ({meta["listen_seconds"]} s windows).");
        sb.AppendLine();
        sb.AppendLine("| Measure | Median | p90 |");
        sb.AppendLine("| --- | ---: | ---: |");

        foreach (var (step, key, label, digits) in Rows)
        {
            if (steps[step]?["summary"]?[key] is { } s)
            {
                sb.AppendLine($"| {label} | {Fmt(s["median"]!.Num(), digits)} | {Fmt(s["p90"]!.Num(), digits)} |");
            }
        }

        if (steps["listen_churn"]?["cpu_delta_s_per_hour"] is { } churn)
            sb.AppendLine($"| listen CPU-s/hour added by file churn | {Fmt(churn.Num(), 2)} | |");
        if (steps["defender_baseline"]?["msmpeng_cpu_s_per_hour"] is { } d)
            sb.AppendLine($"| Defender CPU-s/hour with no flextimed (baseline) | {Fmt(d.Num(), 2)} | |");

        foreach (var step in new[] { "sync_noop", "sync_new_minute", "sync_noop_task_unlogged" })
        {
            if (steps[step]?["route_counts"] is JsonObject counts && counts.Count > 0)
            {
                sb.AppendLine().AppendLine($"Requests per {step.Replace('_', ' ')} run:").AppendLine();
                foreach (var (name, count) in counts) sb.AppendLine($"- {name}: {count}");
            }
        }

        return sb.ToString();
    }

    private static string Fmt(double v, int digits) => double.IsNaN(v) ? "–" : v.ToString("N" + digits, System.Globalization.CultureInfo.InvariantCulture);
}
