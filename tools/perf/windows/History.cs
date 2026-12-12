using System.Text;
using System.Text.Json;
using Flextime;
using Google.Protobuf;

namespace PerfWin;

/// <summary>
/// The synthetic history, as perf.py gen writes it on macOS: about 690
/// days ending today, hourly files, weekday hours with a lunch gap, some
/// evenings and weekends, two holidays, a trip in another zone, and places
/// for the last 50 days.  Seeded, so the same every run; not the same
/// numbers as Python's generator, the same shape.  Run as the benchmark
/// user only: it writes that user's real Flextime folder.
/// </summary>
public static class History
{
    private const ulong Office = 0x1A2B3C4D5E6F;
    private const ulong Home = 0x0F1E2D3C4B5A;
    public const string ComputerId = "be0c4b3e5f0a1d27";
    private const string Stockholm = "Europe/Stockholm";
    private const string London = "Europe/London";

    public static string Root => Path.GetFullPath(Path.Combine(Constants.MeasurementsFolder, ".."));

    public static void Guard()
    {
        if (!string.Equals(Environment.UserName, Program.BenchUser, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"refusing: running as {Environment.UserName}, not {Program.BenchUser}");
        }

        if (!Root.Contains($@"\{Program.BenchUser}\", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"refusing: {Root} is not the benchmark user's folder");
        }
    }

    public static void Generate(int days, int seed, string infoPath)
    {
        Guard();
        var root = Root;
        var folder = Path.Combine(root, "measurements");

        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(folder);

        var rng = new Random(seed);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        var first = today.AddDays(-(days - 1));
        var placesFrom = today.AddDays(-50);
        var trip = Enumerable.Range(0, 3).Select(i => today.AddDays(-(120 + i))).ToHashSet();
        var holidays = Enumerable.Range(0, 21).Select(i => today.AddDays(-(150 + i)))
            .Concat(Enumerable.Range(0, 9).Select(i => today.AddDays(-(340 + i)))).ToHashSet();

        var files = new Dictionary<string, byte[]>();
        var total = 0;

        for (var day = first; day <= today; day = day.AddDays(1))
        {
            var weekday = ((int)day.DayOfWeek + 6) % 7; // Monday 0, as Python's
            var zone = trip.Contains(day) ? London : Stockholm;
            var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
            var sessions = new List<(int Start, int End)>();

            if (holidays.Contains(day))
            {
            }
            else if (weekday < 5)
            {
                var start = rng.Next(7 * 60, 8 * 60 + 30);
                var lunch = rng.Next(11 * 60 + 15, 11 * 60 + 50);
                var back = lunch + rng.Next(30, 55);
                var end = rng.Next(16 * 60, 17 * 60 + 45);
                sessions.Add((start, lunch));
                sessions.Add((back, end));

                if (rng.NextDouble() < 0.3)
                {
                    var evening = rng.Next(19 * 60 + 30, 21 * 60);
                    sessions.Add((evening, evening + rng.Next(30, 100)));
                }
            }
            else if (rng.NextDouble() < 0.2)
            {
                var start = rng.Next(9 * 60, 15 * 60);
                sessions.Add((start, start + rng.Next(40, 150)));
            }

            if (day == today)
            {
                // Up to a minute ago, so there is a newest file to append to.
                var local = TimeZoneInfo.ConvertTime(now, tz);
                var minuteNow = local.Hour * 60 + local.Minute;
                sessions = [(Math.Max(0, minuteNow - 45), minuteNow)];
            }

            long Stamp(int minute) => new DateTimeOffset(day.ToDateTime(new TimeOnly(minute / 60, minute % 60)),
                tz.GetUtcOffset(day.ToDateTime(new TimeOnly(minute / 60, minute % 60)))).ToUnixTimeSeconds();

            var placePoints = new List<(long At, ulong Router)>();

            if (day >= placesFrom && sessions.Count > 0)
            {
                placePoints.Add((Stamp(sessions[0].Start) - 30, weekday is 1 or 3 ? Office : Home));

                if (weekday == 3 && sessions.Count > 1)
                {
                    placePoints.Add((Stamp(sessions[1].Start) - 30, Home));
                }
            }

            var stamps = new List<long>();

            foreach (var (start, end) in sessions)
            {
                for (var minute = start; minute < end; minute++)
                {
                    if (rng.NextDouble() < 0.88)
                    {
                        stamps.Add(Stamp(minute) + rng.Next(0, 3));
                    }
                }
            }

            stamps = stamps.Where(s => s < now.ToUnixTimeSeconds() - 60).ToList();

            if (stamps.Count == 0)
            {
                continue;
            }

            var chunk = new List<Measurement>();
            long chunkStart = -1;

            void Flush()
            {
                if (chunk.Count == 0)
                {
                    return;
                }

                var firstStamp = (long)chunk[0].Timestamp;
                var lastStamp = (long)chunk[^1].Timestamp;
                var name = DateTimeOffset.FromUnixTimeSeconds(firstStamp).UtcDateTime.ToString("yyyy-MM-ddTHHmmss") + ".bin";
                var inFile = placePoints.Where(p => p.At <= lastStamp).ToList();
                var effective = inFile.Where(p => p.At <= firstStamp).TakeLast(1).Concat(inFile.Where(p => p.At > firstStamp));
                var seen = new HashSet<ulong>();
                var file = new Measurements { Interval = 60, Zone = zone };
                file.Measurements_.AddRange(chunk);

                foreach (var (at, router) in effective)
                {
                    var place = new Place { Timestamp = (uint)at, Router = router };

                    if (router == Office && seen.Add(router))
                    {
                        place.Hint = "omegapoint.se";
                    }

                    seen.Add(router);
                    file.Places.Add(place);
                }

                files[name] = file.ToByteArray();
                total += chunk.Count;
            }

            for (var i = 0; i < stamps.Count; i++)
            {
                if (chunkStart < 0 || stamps[i] >= chunkStart + 3600)
                {
                    Flush();
                    chunk = [];
                    chunkStart = stamps[i];
                }

                chunk.Add(new Measurement
                {
                    Timestamp = (uint)stamps[i],
                    Kind = i == 0 ? Measurement.Types.Kind.Start : Measurement.Types.Kind.Measurement,
                    Idle = (uint)rng.Next(0, 50),
                });
            }

            Flush();
        }

        long size = 0;

        foreach (var (name, data) in files)
        {
            File.WriteAllBytes(Path.Combine(folder, name), data);
            size += data.Length;
        }

        File.WriteAllText(Path.Combine(root, "computer.txt"), $"{ComputerId}\nbench-host");
        // A sign-in that never needs a refresh: nothing goes to Entra.
        File.WriteAllText(Path.Combine(root, "user"), $"{FakeToken()}\n2099-12-31T00:00:00.0000000+00:00\nbench-refresh\n");
        // No location.txt: location off, as advised for Windows.

        var info = new { days, files = files.Count, measurements = total, bytes = size, seed, root };
        File.WriteAllText(infoPath, JsonSerializer.Serialize(info));
        Console.WriteLine(JsonSerializer.Serialize(info));
    }

    /// <summary>One more minute at the end of the newest file, as listen would.</summary>
    public static void AppendMinute()
    {
        Guard();
        var folder = Path.Combine(Root, "measurements");
        var newest = Directory.GetFiles(folder, "*.bin").Max(StringComparer.Ordinal)!;
        var file = Measurements.Parser.ParseFrom(File.ReadAllBytes(newest));
        var last = file.Measurements_.Count == 0 ? 0 : file.Measurements_.Max(m => (long)m.Timestamp);
        var stamp = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), last + 1);
        file.Measurements_.Add(new Measurement { Timestamp = (uint)stamp, Kind = Measurement.Types.Kind.Measurement, Idle = 3 });
        File.WriteAllBytes(newest, file.ToByteArray());
    }

    /// <summary>
    /// Rewrites the newest file <paramref name="count"/> times, as listen
    /// flushes a minute: a temporary file renamed over it.  Dry, it only
    /// waits as long, for the same process without the writes.
    /// </summary>
    public static void Rewrite(int count, int intervalMs, bool dry)
    {
        Guard();
        var folder = Path.Combine(Root, "measurements");
        var newest = Directory.GetFiles(folder, "*.bin").Max(StringComparer.Ordinal)!;
        var bytes = File.ReadAllBytes(newest);

        for (var i = 0; i < count; i++)
        {
            if (!dry)
            {
                try
                {
                    PrivateFile.Replace(newest, stream => stream.Write(bytes));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"rewrite {i + 1} refused: {exception.Message}");
                }
            }

            Thread.Sleep(intervalMs);
        }
    }

    private static string FakeToken()
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return string.Join('.',
            Part("""{"alg":"none","typ":"JWT"}"""),
            Part("""{"oid":"00000000-0000-4000-8000-00000000be0c","exp":4102444800}"""),
            "YmVuY2g");
    }
}
