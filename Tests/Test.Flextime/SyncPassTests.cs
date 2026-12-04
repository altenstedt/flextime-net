using System.Globalization;
using System.Net;
using System.Text;
using Flextime;
using Flextime.Daemon;
using Google.Protobuf;

namespace Test.Flextime;

// A scheduled sync with nothing new ends before any request; anything
// wrong or changed means a full pass, as before.
public class SyncPassTests : IDisposable
{
    private const string ComputerId = "0123456789abcdef";

    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-sync-pass-tests-{Guid.NewGuid():N}");

    private string Measurements => Path.Combine(folder, "measurements");

    private string RecordPath => Path.Combine(folder, "sync-pass.txt");

    private string ReconcilePath => Path.Combine(folder, "reconcile.txt");

    private readonly uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private readonly string file;

    public SyncPassTests()
    {
        Directory.CreateDirectory(Measurements);

        file = Path.Combine(Measurements, Name(DateTime.UtcNow.AddMinutes(-30)));

        Write(file, "Europe/Stockholm", now - 600, now - 540);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private static string Name(DateTime utc) =>
        utc.ToString("yyyy-MM-ddTHHmmss", CultureInfo.InvariantCulture) + ".bin";

    private static void Write(string path, string zone, params uint[] timestamps)
    {
        var measurements = new Measurements { Interval = 60, Zone = zone };

        measurements.Measurements_.AddRange(timestamps.Select(timestamp =>
            new Measurement { Timestamp = timestamp, Kind = Measurement.Types.Kind.Measurement }));

        MeasurementFiles.Replace(path, measurements);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        private readonly List<string> requests = [];

        public HttpStatusCode Upload { get; set; } = HttpStatusCode.NoContent;

        // Runs as the summary is asked for: what listen might do meanwhile.
        public Action? OnSummary { get; set; }

        public int Count
        {
            get
            {
                lock (requests)
                {
                    return requests.Count;
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.PathAndQuery;

            lock (requests)
            {
                requests.Add($"{request.Method} {uri}");
            }

            if (request.Method == HttpMethod.Get && uri.Contains("api-version=1.5"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Get)
            {
                OnSummary?.Invoke();

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"name":"Test","items":[]}""", Encoding.UTF8, "application/json"),
                });
            }

            if (request.Method == HttpMethod.Patch)
            {
                return Task.FromResult(new HttpResponseMessage(Upload));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.example/") };
    }

    // One scheduled sync: a process of its own every time.
    private Sync CreateSync(FakeApi api, string computerId = ComputerId) =>
        new(new Factory(api), new Computer(computerId, "Test"))
        {
            Folder = Measurements,
            ReconcilePath = ReconcilePath,
            LocationPath = Path.Combine(folder, "location.txt"),
            LocationClearPath = Path.Combine(folder, "location-clear.txt"),
            PendingMarks = new PendingMarks(Path.Combine(folder, "pause-mark.txt"), Path.Combine(folder, "pause-mark.lock")),
            ListenRunning = () => false,
        };

    // Requests one scheduled run makes.
    private async Task<int> Run(FakeApi? api = null, bool skipUnchanged = true)
    {
        api ??= new FakeApi();

        await CreateSync(api).SyncAndPrint(skipUnchanged);

        return api.Count;
    }

    // A complete pass, recorded, and the full compare not due.
    private async Task Settled()
    {
        Assert.NotEqual(0, await Run());
        Assert.True(File.Exists(RecordPath));
        Assert.True(File.Exists(ReconcilePath));
    }

    private (DateTimeOffset Started, string Fingerprint) Record() => SyncPass.Last(RecordPath)!.Value;

    [Fact]
    public void The_record_lies_next_to_the_measurements()
    {
        Assert.Equal(Path.GetFullPath(RecordPath), Path.GetFullPath(CreateSync(new FakeApi()).SyncPassPath));
    }

    [Fact]
    public async Task A_scheduled_sync_with_nothing_new_asks_nothing()
    {
        await Settled();

        Assert.Equal(0, await Run());
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_skip_leaves_the_record_as_it_was()
    {
        await Settled();

        var before = File.ReadAllText(RecordPath);

        await Run();

        Assert.Equal(before, File.ReadAllText(RecordPath));
    }

    [Fact]
    public async Task A_sync_run_by_hand_always_asks()
    {
        await Settled();

        Assert.NotEqual(0, await Run(skipUnchanged: false));
    }

    [Fact]
    public async Task The_daily_full_compare_is_never_skipped()
    {
        await Settled();

        File.Delete(ReconcilePath);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_full_compare_due_by_its_stamp_is_never_skipped()
    {
        await Settled();

        File.WriteAllText(ReconcilePath, DateTimeOffset.UtcNow.AddDays(-2).ToString("O"));

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_new_minute_is_sent()
    {
        await Settled();

        Write(file, "Europe/Stockholm", now - 600, now - 540, now - 480);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_file_rewritten_to_the_same_size_is_sent()
    {
        await Settled();

        var bytes = File.ReadAllBytes(file);

        File.WriteAllBytes(file, bytes);
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(1));

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_new_file_is_sent()
    {
        await Settled();

        Write(Path.Combine(Measurements, Name(DateTime.UtcNow)), "Europe/Stockholm", now);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_removed_file_means_a_full_pass()
    {
        await Settled();

        File.Delete(file);

        Assert.NotEqual(0, await Run());
    }

    [Theory]
    [InlineData("location.txt", "on\n")]
    [InlineData("location-clear.txt", "1760256000\nx\ndelete pending\n")]
    [InlineData("user", "{}")]
    public async Task A_changed_setting_or_sign_in_means_a_full_pass(string name, string content)
    {
        await Settled();

        File.WriteAllText(Path.Combine(folder, name), content);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task Another_computer_id_means_a_full_pass()
    {
        await Settled();

        var api = new FakeApi();

        await CreateSync(api, "fedcba9876543210").SyncAndPrint(skipUnchanged: true);

        Assert.NotEqual(0, api.Count);
    }

    [Fact]
    public async Task A_waiting_not_work_mark_means_a_full_pass()
    {
        await Settled();

        File.WriteAllText(Path.Combine(folder, "pause-mark.txt"), "anything");

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_hostname_not_reported_today_means_a_full_pass()
    {
        await Settled();

        File.Delete(Path.Combine(folder, StateFiles.HostnameReportName));

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_new_day_means_a_full_pass()
    {
        await Settled();

        // The same files, fingerprinted for another window: what the
        // next day's run finds.
        var (started, _) = Record();
        var other = SyncPass.Fingerprint(Measurements, DateOnly.FromDateTime(DateTime.Today).AddDays(-6), [], "x");

        Assert.NotEqual(Record().Fingerprint, other);
        Assert.True(SyncPass.Record(RecordPath, started, other!));
        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_record_older_than_the_maximum_age_means_a_full_pass()
    {
        await Settled();

        var (_, fingerprint) = Record();

        SyncPass.Record(RecordPath, DateTimeOffset.UtcNow - SyncPass.MaxAge, fingerprint);

        Assert.NotEqual(0, await Run());

        // And the full pass records itself again.
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_record_just_inside_the_maximum_age_skips()
    {
        await Settled();

        var (_, fingerprint) = Record();

        SyncPass.Record(RecordPath, DateTimeOffset.UtcNow - SyncPass.MaxAge + TimeSpan.FromMinutes(1), fingerprint);

        Assert.Equal(0, await Run());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(60 * 24 * 365)]
    public async Task A_record_from_the_future_means_a_full_pass(int minutes)
    {
        // A clock that was ahead, or has since been put back: a record
        // stamped later than now never holds a pass back.
        await Settled();

        var (_, fingerprint) = Record();

        SyncPass.Record(RecordPath, DateTimeOffset.UtcNow.AddMinutes(minutes), fingerprint);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public void Unchanged_is_by_this_clock()
    {
        var path = Path.Combine(folder, "record.txt");
        var started = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

        SyncPass.Record(path, started, "AB");

        Assert.True(SyncPass.Unchanged(path, "AB", started));
        Assert.True(SyncPass.Unchanged(path, "AB", started + SyncPass.MaxAge - TimeSpan.FromSeconds(1)));
        Assert.False(SyncPass.Unchanged(path, "AB", started + SyncPass.MaxAge));
        Assert.False(SyncPass.Unchanged(path, "AB", started - TimeSpan.FromSeconds(1)));
        Assert.False(SyncPass.Unchanged(path, "AB", started + TimeSpan.FromDays(400)));
        Assert.False(SyncPass.Unchanged(path, "AC", started));
    }

    public static TheoryData<string> BrokenRecords => new()
    {
        "",
        "\n",
        "garbage",
        "flextime sync pass 1\n",
        // Cut short: no final line break.
        "flextime sync pass 1\n{started}\n{fingerprint}",
        "flextime sync pass 1\n{started}\n",
        "flextime sync pass 2\n{started}\n{fingerprint}\n",
        "flextime sync pass 1\nsoon\n{fingerprint}\n",
        "flextime sync pass 1\n-{started}\n{fingerprint}\n",
        "flextime sync pass 1\n99999999999999999999\n{fingerprint}\n",
        "flextime sync pass 1\n{started}\n{fingerprint}0\n",
        "flextime sync pass 1\n{started}\n{fingerprint}\nmore\n",
        "flextime sync pass 1\r\n{started}\r\n{fingerprint}\r\n",
    };

    [Theory]
    [MemberData(nameof(BrokenRecords))]
    public async Task A_record_that_is_wrong_in_any_way_means_a_full_pass(string content)
    {
        await Settled();

        var (started, fingerprint) = Record();

        File.WriteAllText(RecordPath, content
            .Replace("{started}", started.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))
            .Replace("{fingerprint}", fingerprint));

        Assert.NotEqual(0, await Run());

        // Written whole again by that pass.
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_record_that_is_not_text_means_a_full_pass()
    {
        await Settled();

        File.WriteAllBytes(RecordPath, [0xff, 0xfe, 0x00, 0x0a]);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task An_oversized_record_is_not_read()
    {
        await Settled();

        File.AppendAllText(RecordPath, new string('x', CacheFile.MaxBytes));

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_linked_record_is_not_followed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await Settled();

        var target = Path.Combine(folder, "elsewhere.txt");

        File.Move(RecordPath, target);
        File.CreateSymbolicLink(RecordPath, target);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_record_that_cannot_be_written_only_costs_requests()
    {
        Directory.CreateDirectory(RecordPath);

        Assert.NotEqual(0, await Run());
        Assert.NotEqual(0, await Run());
        Assert.True(Directory.Exists(RecordPath));
    }

    [Fact]
    public async Task A_record_that_cannot_be_read_means_a_full_pass()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await Settled();

        File.SetUnixFileMode(RecordPath, UnixFileMode.None);

        try
        {
            Assert.NotEqual(0, await Run());
        }
        finally
        {
            File.SetUnixFileMode(RecordPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_failed_upload_is_not_recorded()
    {
        var api = new FakeApi { Upload = HttpStatusCode.ServiceUnavailable };

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateSync(api).SyncAndPrint(skipUnchanged: true));

        Assert.False(File.Exists(RecordPath));
        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_pass_that_warned_is_not_recorded()
    {
        // Location on, and an API without places: the places wait, and
        // so the next run asks again.
        File.WriteAllText(Path.Combine(folder, "location.txt"), "on\n");

        Assert.NotEqual(0, await Run());
        Assert.False(File.Exists(RecordPath));
        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_pass_that_could_not_read_a_file_is_not_recorded()
    {
        File.WriteAllBytes(Path.Combine(Measurements, Name(DateTime.UtcNow.AddMinutes(-10))), [0x0a, 0xff, 0xff]);

        Assert.NotEqual(0, await Run());
        Assert.False(File.Exists(RecordPath));
        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task A_pass_that_left_out_a_file_in_an_unknown_zone_is_not_recorded()
    {
        Write(Path.Combine(Measurements, Name(DateTime.UtcNow.AddMinutes(-10))), "Mars/Olympus_Mons", now - 300);

        Assert.NotEqual(0, await Run());
        Assert.False(File.Exists(RecordPath));
    }

    [Fact]
    public async Task A_minute_written_during_a_pass_is_sent_by_the_next()
    {
        // Listen writes while the pass runs: the record holds what the
        // files were before, so the next run sees the change.
        var api = new FakeApi { OnSummary = () => Write(file, "Europe/Stockholm", now - 600, now - 540, now - 480) };

        await CreateSync(api).SyncAndPrint(skipUnchanged: true);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public async Task Syncs_at_the_same_time_never_hide_a_change()
    {
        await Run();

        // Several at once, with listen writing in the middle of them.
        var api = new FakeApi { OnSummary = () => Write(file, "Europe/Stockholm", now - 600, now - 540, now - 480) };

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Task.Run(() => CreateSync(api).SyncAndPrint(skipUnchanged: false))));

        // Whichever wrote the record last, it is whole, and it holds
        // files from before the write or after it.  Before: the next
        // run asks.  After: that pass read the new minute.
        Assert.NotNull(SyncPass.Last(RecordPath));

        // And a later change is always seen.
        Write(file, "Europe/Stockholm", now - 600, now - 540, now - 480, now - 420);

        Assert.NotEqual(0, await Run());
    }

    [Fact]
    public void The_fingerprint_reads_no_file()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Unreadable, yet a fingerprint: only names, sizes and times count.
        File.SetUnixFileMode(file, UnixFileMode.None);

        try
        {
            Assert.NotNull(SyncPass.Fingerprint(Measurements, DateOnly.FromDateTime(DateTime.Today).AddDays(-7), [], "x"));
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void The_fingerprint_leaves_out_files_before_the_window()
    {
        var since = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);
        var before = SyncPass.Fingerprint(Measurements, since, [], "x");

        // Two files well before the window: only the newer one can reach
        // into it, and only while it is the last before.
        var old = DateTime.UtcNow.AddDays(-30);

        Write(Path.Combine(Measurements, Name(old)), "Europe/Stockholm", 1);
        Write(Path.Combine(Measurements, Name(old.AddDays(1))), "Europe/Stockholm", 2);

        var after = SyncPass.Fingerprint(Measurements, since, [], "x");

        Assert.NotEqual(before, after);

        Write(Path.Combine(Measurements, Name(old)), "Europe/Stockholm", 1, 3);

        Assert.Equal(after, SyncPass.Fingerprint(Measurements, since, [], "x"));
    }

    [Fact]
    public void The_fingerprint_tells_values_apart()
    {
        var since = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);

        Assert.NotEqual(
            SyncPass.Fingerprint(Measurements, since, [], "ab", "c"),
            SyncPass.Fingerprint(Measurements, since, [], "a", "bc"));
        Assert.NotEqual(
            SyncPass.Fingerprint(Measurements, since, [], (string?)null),
            SyncPass.Fingerprint(Measurements, since, [], ""));
    }

    [Fact]
    public void The_fingerprint_tells_a_missing_state_file_from_an_empty_one_and_a_directory()
    {
        var since = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);
        var path = Path.Combine(folder, "state.txt");

        var missing = SyncPass.Fingerprint(Measurements, since, [path]);

        File.WriteAllText(path, "");

        var empty = SyncPass.Fingerprint(Measurements, since, [path]);

        File.Delete(path);
        Directory.CreateDirectory(path);

        var directory = SyncPass.Fingerprint(Measurements, since, [path]);

        Assert.Equal(3, new[] { missing, empty, directory }.Distinct().Count());
    }

    [Fact]
    public void The_fingerprint_of_a_listing_is_that_of_the_folder()
    {
        var since = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);
        var files = MeasurementFiles.From(Measurements, MeasurementFiles.WindowStart(since));

        Assert.Equal(
            SyncPass.Fingerprint(Measurements, since, [ReconcilePath], "x"),
            SyncPass.Fingerprint(files, since, [ReconcilePath], "x"));
    }

    [Fact]
    public void The_fingerprint_tells_a_link_from_its_target()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var since = DateOnly.FromDateTime(DateTime.Today).AddDays(-7);
        var path = Path.Combine(folder, "state.txt");
        var target = Path.Combine(folder, "target.txt");

        File.WriteAllText(target, "on\n");
        File.Copy(target, path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(target));

        var copy = SyncPass.Fingerprint(Measurements, since, [path]);

        File.Delete(path);
        File.CreateSymbolicLink(path, target);

        var link = SyncPass.Fingerprint(Measurements, since, [path]);

        File.Delete(path);
        File.CreateSymbolicLink(path, Path.Combine(folder, "other.txt"));

        var dangling = SyncPass.Fingerprint(Measurements, since, [path]);

        Assert.Equal(3, new[] { copy, link, dangling }.Distinct().Count());
    }
}
