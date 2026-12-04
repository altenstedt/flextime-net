using Flextime;
using Flextime.Daemon;
using Google.Protobuf;

namespace Test.Flextime;

public class LocationClientTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"flextime-location-client-tests-{Guid.NewGuid():N}");

    private string Measurements => Path.Combine(folder, "measurements");
    private string MarkerPath => Path.Combine(folder, "location-clear.txt");
    private string LocationPath => Path.Combine(folder, "location.txt");

    public LocationClientTests()
    {
        Directory.CreateDirectory(Measurements);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    private string Write(string name, uint[] measurements, params uint[] places)
    {
        var file = new Measurements { Interval = 60, Zone = "UTC" };

        file.Measurements_.AddRange(measurements.Select(timestamp => new Measurement { Timestamp = timestamp, Kind = Measurement.Types.Kind.Measurement }));
        file.Places.AddRange(places.Select(timestamp => new Place { Timestamp = timestamp, Router = 7 }));

        var path = Path.Combine(Measurements, name);

        using var stream = File.Create(path);

        file.WriteTo(stream);

        return path;
    }

    private static Measurements Parse(string path)
    {
        using var stream = File.OpenRead(path);

        return global::Measurements.Parser.ParseFrom(stream);
    }

    [Fact]
    public void On_refuses_without_login()
    {
        Assert.False(LocationClient.TurnOn(authenticated: false, "user", LocationPath));
        Assert.False(LocationClient.TurnOn(authenticated: true, userId: null, LocationPath));
        Assert.False(Location.IsOn(LocationPath));

        Assert.True(LocationClient.TurnOn(authenticated: true, "user", LocationPath));
        Assert.True(Location.IsOn(LocationPath));
    }

    [Fact]
    public async Task Clear_writes_the_marker_before_anything_else_and_confirms_after_delete()
    {
        var older = Write("2026-10-12T080000.bin", [1000, 1060], 900, 1030);
        var newest = Write("2026-10-12T090000.bin", [4600], 1030, 4630);

        ClearMarker? seenByDelete = null;
        var olderPlacesSeenByDelete = -1;

        var outcome = await LocationClient.ClearComputer(5000, (_, _) =>
        {
            seenByDelete = Location.ReadClear(MarkerPath);
            olderPlacesSeenByDelete = Parse(older).Places.Count;

            return Task.FromResult<long?>(null);
        }, Measurements, MarkerPath, listenRunning: false, TestContext.Current.CancellationToken);

        Assert.Equal(new ClearMarker(5000, Pending: true), seenByDelete);
        Assert.Equal(0, olderPlacesSeenByDelete);
        Assert.Equal(new ClearOutcome(2, null), outcome);
        Assert.Equal(new ClearMarker(5000, Pending: false), Location.ReadClear(MarkerPath));

        Assert.Empty(Parse(older).Places);
        Assert.Empty(Parse(newest).Places);
        Assert.Equal([1000u, 1060u], Parse(older).Measurements_.Select(item => item.Timestamp));
        Assert.Equal([4600u], Parse(newest).Measurements_.Select(item => item.Timestamp));
    }

    [Fact]
    public async Task Clear_leaves_the_file_listen_writes()
    {
        Write("2026-10-12T080000.bin", [1000], 900);
        var newest = Write("2026-10-12T090000.bin", [4600], 4630);

        var outcome = await LocationClient.ClearComputer(5000, null, Measurements, MarkerPath, listenRunning: true,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.Rewritten);
        Assert.Single(Parse(newest).Places);
    }

    [Fact]
    public async Task Failed_delete_keeps_the_marker_pending()
    {
        Write("2026-10-12T080000.bin", [1000], 900);

        var outcome = await LocationClient.ClearComputer(
            5000,
            (_, _) => throw new HttpRequestException("Response status code does not indicate success: 503 (Service Unavailable)."),
            Measurements, MarkerPath, listenRunning: false, TestContext.Current.CancellationToken);

        Assert.Contains("503", outcome.Error);
        Assert.Equal(new ClearMarker(5000, Pending: true), Location.ReadClear(MarkerPath));
    }

    [Fact]
    public async Task Clear_without_login_clears_locally_and_stays_pending()
    {
        var file = Write("2026-10-12T080000.bin", [1000], 900);

        var outcome = await LocationClient.ClearComputer(5000, null, Measurements, MarkerPath, listenRunning: false,
            TestContext.Current.CancellationToken);

        Assert.Equal(new ClearOutcome(1, null), outcome);
        Assert.Empty(Parse(file).Places);
        Assert.True(Location.ReadClear(MarkerPath)!.Pending);
    }

    [Fact]
    public async Task Confirm_does_not_settle_a_newer_clear()
    {
        Location.WriteClear(new ClearMarker(6000, Pending: true), MarkerPath);

        await LocationClient.ConfirmDelete(5000, null, MarkerPath, Measurements, listenRunning: false, TimeSpan.Zero,
            TestContext.Current.CancellationToken);

        Assert.Equal(new ClearMarker(6000, Pending: true), Location.ReadClear(MarkerPath));
    }

    [Fact]
    public async Task Confirm_takes_a_later_server_time_but_leaves_a_newer_clear_pending()
    {
        Write("2026-10-12T080000.bin", [1000], 900, 6500, 7500);

        Location.WriteClear(new ClearMarker(6000, Pending: true), MarkerPath);

        // The delete sent at 5000 came back at 7000: a clear from
        // another computer was later still.
        Assert.Equal(1, await LocationClient.ConfirmDelete(5000, 7000, MarkerPath, Measurements, listenRunning: false,
            TimeSpan.Zero, TestContext.Current.CancellationToken));

        Assert.Equal(new ClearMarker(7000, Pending: true), Location.ReadClear(MarkerPath));
        Assert.Equal([7500u], Parse(Path.Combine(Measurements, "2026-10-12T080000.bin")).Places.Select(place => place.Timestamp));
    }

    [Fact]
    public async Task Confirm_never_moves_the_marker_back_or_far_ahead()
    {
        Location.WriteClear(new ClearMarker(5000, Pending: true), MarkerPath);

        // A server clock behind this one answers less than was sent.
        await LocationClient.ConfirmDelete(5000, 4000, MarkerPath, Measurements, listenRunning: false, TimeSpan.Zero,
            TestContext.Current.CancellationToken);

        Assert.Equal(new ClearMarker(5000, Pending: false), Location.ReadClear(MarkerPath));

        Location.WriteClear(new ClearMarker(5000, Pending: true), MarkerPath);

        await LocationClient.ConfirmDelete(5000, DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds(), MarkerPath, Measurements,
            listenRunning: false, TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.Equal(new ClearMarker(5000, Pending: false), Location.ReadClear(MarkerPath));
    }

    [Fact]
    public async Task Confirm_waits_for_the_lock_and_leaves_the_marker_when_it_is_held()
    {
        Location.WriteClear(new ClearMarker(5000, Pending: true), MarkerPath);

        using (SingleInstance.TryAcquire(LocationClient.MarkerLockPath(MarkerPath)))
        {
            Assert.Null(await LocationClient.ConfirmDelete(5000, 5000, MarkerPath, Measurements, listenRunning: false,
                TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken));
        }

        Assert.True(Location.ReadClear(MarkerPath)!.Pending);
    }

    [Fact]
    public async Task A_clear_while_the_marker_is_locked_clears_nothing()
    {
        var file = Write("2026-10-12T080000.bin", [1000], 900);
        var deleted = false;

        ClearOutcome outcome;

        using (SingleInstance.TryAcquire(LocationClient.MarkerLockPath(MarkerPath)))
        {
            outcome = await LocationClient.ClearComputer(5000, (_, _) =>
            {
                deleted = true;

                return Task.FromResult<long?>(5000);
            }, Measurements, MarkerPath, listenRunning: false, TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(200));
        }

        Assert.True(outcome.Busy);
        Assert.False(deleted);
        Assert.Null(Location.ReadClear(MarkerPath));
        Assert.Single(Parse(file).Places);
    }

    [Fact]
    public async Task A_clear_sends_the_marker_time_and_settles_on_the_answer()
    {
        Write("2026-10-12T080000.bin", [1000], 900, 5100, 5300);

        uint? sent = null;

        var outcome = await LocationClient.ClearComputer(5000, (at, _) =>
        {
            sent = at;

            // Cleared later from another computer.
            return Task.FromResult<long?>(5200);
        }, Measurements, MarkerPath, listenRunning: false, TestContext.Current.CancellationToken);

        Assert.Equal(5000u, sent);
        Assert.Null(outcome.Error);
        Assert.Equal(new ClearMarker(5200, Pending: false), Location.ReadClear(MarkerPath));
        Assert.Equal([5300u], Parse(Path.Combine(Measurements, "2026-10-12T080000.bin")).Places.Select(place => place.Timestamp));
    }

    [Fact]
    public async Task A_clear_never_moves_the_marker_back()
    {
        Location.WriteClear(new ClearMarker(6000, Pending: false), MarkerPath);

        uint? sent = null;

        await LocationClient.ClearComputer(5000, (at, _) =>
        {
            sent = at;

            return Task.FromResult<long?>(at);
        }, Measurements, MarkerPath, listenRunning: false, TestContext.Current.CancellationToken);

        Assert.Equal(6000u, sent);
        Assert.Equal(new ClearMarker(6000, Pending: false), Location.ReadClear(MarkerPath));
    }

    [Fact]
    public async Task Clears_adoptions_and_listen_at_once_never_lose_a_newer_marker()
    {
        // Change points every 10 s over the whole range, in older files
        // only, so every clear and adoption rewrites some.
        for (var hour = 0; hour < 4; hour++)
        {
            Write($"2026-10-12T0{hour}0000.bin", [1000],
                Enumerable.Range(0, 100).Select(index => (uint)(1000 + hour * 1000 + index * 10)).ToArray());
        }

        var cancellation = TestContext.Current.CancellationToken;
        var wait = TimeSpan.FromSeconds(30);

        // The highest time of all is a clear whose delete fails: it must
        // end pending, whatever ran around it.
        const uint last = 5000;

        var clears = Task.Run(async () =>
        {
            for (var at = 1100u; at <= last; at += 100)
            {
                var fails = at == last || at % 200 == 0;

                var outcome = await LocationClient.ClearComputer(at, (marked, _) =>
                    fails ? throw new HttpRequestException("No route to host") : Task.FromResult<long?>(marked),
                    Measurements, MarkerPath, listenRunning: false, cancellation, wait);

                Assert.False(outcome.Busy);
            }
        }, cancellation);

        var adoptions = Task.Run(async () =>
        {
            for (var at = 1050u; at < last; at += 150)
            {
                Assert.NotNull(await LocationClient.Adopt(at, MarkerPath, Measurements, listenRunning: false, wait, cancellation));
            }
        }, cancellation);

        var toggles = Task.Run(() =>
        {
            for (var index = 0; index < 200; index++)
            {
                Location.SetOn(index % 2 == 0, LocationPath);
            }
        }, cancellation);

        // listen: every tick reads both files, without the lock.
        var seen = new List<uint>();
        var torn = 0;

        var writers = Task.WhenAll(clears, adoptions, toggles);

        Location.SetOn(true, LocationPath);

        while (!writers.IsCompleted)
        {
            // Never removed once written, so from then on every read
            // must find a whole marker.
            if (Location.ReadClear(MarkerPath) is { } marker)
            {
                seen.Add(marker.At);
            }
            else if (seen.Count > 0)
            {
                torn++;
            }

            if (StateFiles.TryRead(LocationPath) is not [var state, _] || state is not ("on" or "off"))
            {
                torn++;
            }
        }

        await writers;

        Assert.Equal(0, torn);
        Assert.Equal(seen.Order(), seen);
        Assert.Equal(new ClearMarker(last, Pending: true), Location.ReadClear(MarkerPath));

        // Every older file was cleared up to the last time, and none got
        // back what another clear had removed.
        foreach (var file in Directory.EnumerateFiles(Measurements))
        {
            Assert.All(Parse(file).Places, place => Assert.True(place.Timestamp >= last));
        }
    }

    [Fact]
    public void State_files_can_be_replaced_while_they_are_read()
    {
        Location.SetOn(true, LocationPath);
        Location.WriteClear(new ClearMarker(5000, Pending: true), MarkerPath);

        // As a reader holds them: StateFiles.TryRead's sharing.
        using var location = new FileStream(LocationPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var marker = new FileStream(MarkerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        Location.SetOn(false, LocationPath);
        Location.WriteClear(new ClearMarker(6000, Pending: false), MarkerPath);

        Assert.False(Location.IsOn(LocationPath));
        Assert.Equal(new ClearMarker(6000, Pending: false), Location.ReadClear(MarkerPath));

        // The reader still has the old file whole.
        Assert.StartsWith("on", new StreamReader(location).ReadToEnd());
        Assert.StartsWith("5000", new StreamReader(marker).ReadToEnd());
    }

    [Fact]
    public void State_files_stay_private()
    {
        Location.SetOn(true, LocationPath);
        Location.WriteClear(new ClearMarker(5000, Pending: true), MarkerPath);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LocationPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(MarkerPath));
        }

        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp"));
    }

    [Fact]
    public void The_marker_lock_lies_next_to_the_marker()
    {
        Assert.Equal(StateFiles.LocationClearLockPath, LocationClient.MarkerLockPath(StateFiles.LocationClearPath));
    }

    [Fact]
    public async Task DeleteEscapesTheComputerId()
    {
        var handler = new RecordingHandler();
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.example/") };

        await LocationClient.Delete(httpClient, "../a b?c#d", TestContext.Current.CancellationToken);

        Assert.Equal("/..%2Fa%20b%3Fc%23d/places?api-version=1.5", handler.PathAndQuery);
    }

    [Fact]
    public async Task DeleteOwn_sends_the_time_and_reads_the_answer()
    {
        var handler = new RecordingHandler { Respond = _ => Json("""{"placesClearedAt":5200}""") };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.example/") };

        Assert.Equal(5200, await LocationClient.DeleteOwn(httpClient, "../a b", 5000, TestContext.Current.CancellationToken));
        Assert.Equal(["/..%2Fa%20b/places?api-version=1.11&at=5000"], handler.Requests);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest)]
    [InlineData(System.Net.HttpStatusCode.NotFound)]
    public async Task DeleteOwn_falls_back_to_1_5_on_an_older_api(System.Net.HttpStatusCode status)
    {
        var handler = new RecordingHandler
        {
            Respond = request => new HttpResponseMessage(request.RequestUri!.Query.Contains("1.11") ? status : System.Net.HttpStatusCode.NoContent),
        };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.example/") };

        Assert.Null(await LocationClient.DeleteOwn(httpClient, "c", 5000, TestContext.Current.CancellationToken));
        Assert.Equal(["/c/places?api-version=1.11&at=5000", "/c/places?api-version=1.5"], handler.Requests);
    }

    [Fact]
    public async Task DeleteOwn_does_not_fall_back_when_the_server_is_busy()
    {
        var handler = new RecordingHandler { Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.example/") };

        await Assert.ThrowsAsync<HttpRequestException>(() => LocationClient.DeleteOwn(httpClient, "c", 5000, TestContext.Current.CancellationToken));
        Assert.Equal(["/c/places?api-version=1.11&at=5000"], handler.Requests);
    }

    [Fact]
    public async Task Other_computers_are_cleared_at_the_server_time()
    {
        var handler = new RecordingHandler
        {
            Respond = request => request.Method == HttpMethod.Get
                ? Json("""{"items":[{"id":"a","name":"A"},{"id":"self","name":"Self"},{"id":"b"}]}""")
                : new HttpResponseMessage(System.Net.HttpStatusCode.NoContent),
        };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.example/") };

        Assert.True(await LocationClient.ClearOthers(httpClient, "self", TestContext.Current.CancellationToken));

        Assert.Equal(
            ["/computers?api-version=1.1", "/a/places?api-version=1.5", "/b/places?api-version=1.5"],
            handler.Requests);
        Assert.DoesNotContain(handler.Requests, request => request.Contains("at="));
    }

    private static HttpResponseMessage Json(string json) =>
        new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public string? PathAndQuery => Requests.LastOrDefault();

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; init; } = _ => new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);

            return Task.FromResult(Respond(request));
        }
    }
}
