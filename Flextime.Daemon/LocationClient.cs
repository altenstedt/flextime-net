using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Polly.Timeout;

namespace Flextime.Daemon;

/// <summary>
/// The location commands: whether listen records the place, and
/// clearing what it recorded.  The setting lives in a file listen
/// reads every tick, so nothing here needs a restart.
/// </summary>
public class LocationClient(IHttpClientFactory httpClientFactory, DeviceCode deviceCode, Computer computer)
{
    private readonly HttpClient httpClient = httpClientFactory.CreateClient("ApiHttpClient");

    // Every line fits in 80 columns.  location --help explains the rest.
    public const string OnFooter = """
        Name this place under Here now in the web app. See location --help for
        what each line means. Use location off to stop, and location clear to
        remove the history.
        """;

    public const string OffFooter = "Use location on to record the place with the measurements.";

    public async Task<int> Status(bool name, CancellationToken cancellationToken)
    {
        var on = Location.IsOn();

        Console.WriteLine($"Location        :  {(on ? "On" : "Off")}");

        var userId = await Location.ReadUserId();
        var report = await NetworkProbe.Read();
        var reading = Location.ToReading(report, userId);

        if (userId == null)
        {
            Console.WriteLine("Place           :  Unknown, not logged in");
        }
        else if (!reading.Online)
        {
            Console.WriteLine("Place           :  Unknown, no route to the internet");
        }
        else if (reading.Router == 0)
        {
            Console.WriteLine(reading.Pending
                ? "Place           :  Unknown, the router's hardware address is not known yet"
                : "Place           :  Unknown, no router found");
        }
        else
        {
            // Not the hash: the web shows the id the server makes of it,
            // and two ids for one router help nobody.  The web marks the
            // place measured now as "Here now"; name it there.
            // The router the place was taken from, so these lines and
            // the Name line describe the same one.
            var router = Location.CurrentRouter(report);

            Console.WriteLine(router == null
                ? "Place           :  Recorded"
                : $"Place           :  Router {router.Address} on {TerminalText.Clean(router.Interface)}");

            if (name)
            {
                Console.WriteLine($"Name            :  {await LookUpName(on, reading.Router, cancellationToken)}");
            }

            if (router?.NetworkLine is { } line)
            {
                Console.WriteLine(line);
            }

            if (router?.MakerLine is { } maker)
            {
                Console.WriteLine(maker);
            }
        }

        Console.WriteLine($"Route           :  {TerminalText.Clean(NetworkProbe.DescribeRoute(report.Routes, report.VpnServices))}");

        var connected = report.VpnServices?.Where(service => service.Status == "Connected").Select(service => service.Name).ToArray();

        Console.WriteLine(connected == null
            ? "VPN             :  Not listed on this platform"
            : connected.Length == 0
                ? "VPN             :  None connected"
                : $"VPN             :  {TerminalText.Clean(string.Join(", ", connected))}");

        if (Location.ReadClear() is { } marker)
        {
            Console.WriteLine($"Cleared         :  {FormatTime(marker.At)}{(marker.Pending ? ", server delete pending" : string.Empty)}");
        }

        Console.WriteLine();
        Console.WriteLine(on ? OnFooter : OffFooter);

        return 0;
    }

    // Two reads on the server, both on demand only: /ids is one of the
    // rate-limited history reads, so nothing that polls should ask.
    private async Task<string> LookUpName(bool on, ulong current, CancellationToken cancellationToken)
    {
        if (!on)
        {
            return "Unknown, location is off";
        }

        if (!deviceCode.IsAuthenticated || computer.Id == null)
        {
            return "Unknown, not logged in";
        }

        // When the stay at the current router began, as listen recorded
        // it.  Three days of files cover any file naming and most stays;
        // a longer one starts at the window, which the server has too.
        var points = PlaceFiles.Read(Constants.MeasurementsFolder, DateTime.UtcNow.AddDays(-3))
            .Select(item => item.Place)
            .ToList();

        if (PlaceName.StayStart(points, current) is not { } start)
        {
            return "Not recorded yet";
        }

        try
        {
            var from = DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime.Date.AddDays(-1);

            using var ids = JsonDocument.Parse(await httpClient.GetStringAsync(
                $"/ids?api-version=1.8&id={Uri.EscapeDataString(computer.Id)}&from={from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
                cancellationToken));

            var id = PlaceName.RouterAt(ids.RootElement, start);

            if (id == null)
            {
                return "Not synced yet";
            }

            if (id.Length == 0)
            {
                return "Unknown, the server has no router for now";
            }

            using var places = JsonDocument.Parse(await httpClient.GetStringAsync("/store/places?api-version=1.0", cancellationToken));

            return PlaceName.Describe(places.RootElement, id);
        }
        catch (HttpRequestException exception)
        {
            return ServerTrouble(exception.StatusCode);
        }
        catch (Exception exception) when (exception is TimeoutRejectedException or JsonException)
        {
            return ServerTrouble(null);
        }
        catch (TokenRefreshException)
        {
            return "Unknown, log in again";
        }
    }

    /// <summary>The Name line when a read failed: no answer, or the status the server gave.</summary>
    public static string ServerTrouble(HttpStatusCode? status) => status switch
    {
        null => "Unknown, the server could not be reached",
        HttpStatusCode.TooManyRequests => "Unknown, asked too often. Try again in a minute",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Unknown, the server refused the login. Log in again",
        _ => $"Unknown, the server answered {(int)status}",
    };

    public async Task<int> On()
    {
        if (!TurnOn(deviceCode.IsAuthenticated, await Location.ReadUserId()))
        {
            Console.Error.WriteLine("You need to log on first. Use the login command to log in.");

            return 2;
        }

        Console.WriteLine("Location is on. The place is recorded from the next minute.");

        if (!SingleInstance.IsHeld(SingleInstance.ListenLockPath))
        {
            Console.WriteLine("Listen is not running; it starts recording the place when it starts.");
        }

        return 0;
    }

    public int Off()
    {
        Location.SetOn(false);

        Console.WriteLine("Location is off. From the next minute the time has no place; the history is kept. Use location clear to remove it.");

        return 0;
    }

    public async Task<int> Clear(bool allComputers, CancellationToken cancellationToken)
    {
        var at = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        ClearOutcome outcome;

        try
        {
            outcome = await ClearComputer(
                at,
                deviceCode.IsAuthenticated ? (marked, token) => DeleteOwn(httpClient, computer.Id!, marked, token) : null,
                Constants.MeasurementsFolder,
                StateFiles.LocationClearPath,
                SingleInstance.IsHeld(SingleInstance.ListenLockPath),
                cancellationToken);
        }
        catch (TokenRefreshException exception)
        {
            Console.Error.WriteLine(TerminalText.Clean(exception.Message));

            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The marker is written before anything else, so nothing is
            // cleared when it cannot be.
            Console.Error.WriteLine($"Nothing cleared: the clear marker could not be written ({TerminalText.Clean(exception.Message)}).");

            return 1;
        }

        if (outcome.Busy)
        {
            Console.Error.WriteLine("Nothing cleared: another flextimed is clearing places right now. Try again in a moment.");

            return 1;
        }

        Console.WriteLine(outcome.Rewritten == 1
            ? "Place history removed from 1 local file."
            : $"Place history removed from {outcome.Rewritten} local files.");

        if (!deviceCode.IsAuthenticated)
        {
            Console.WriteLine("Not logged in: the server is cleared at the first sync after you log in.");

            return 0;
        }

        var failed = outcome.Error != null;

        if (failed)
        {
            Console.Error.WriteLine($"The server could not be cleared now ({TerminalText.Clean(outcome.Error)}). Sync tries again before it uploads any place.");
        }
        else
        {
            Console.WriteLine("Place history removed from the server for this computer.");
        }

        if (!allComputers)
        {
            return failed ? 1 : 0;
        }

        try
        {
            failed |= !await ClearOthers(httpClient, computer.Id, cancellationToken);
        }
        catch (TokenRefreshException exception)
        {
            Console.Error.WriteLine(TerminalText.Clean(exception.Message));

            return 2;
        }

        return failed ? 1 : 0;
    }

    /// <summary>
    /// Clears every other computer's places on the server, at the
    /// server's time.  False when any of them could not be.
    /// </summary>
    public static async Task<bool> ClearOthers(HttpClient httpClient, string? computerId, CancellationToken cancellationToken)
    {
        var cleared = true;

        try
        {
            var known = await httpClient.GetFromJsonAsync(
                "/computers?api-version=1.1",
                PrintDataSourceGenerationContext.Default.ComputersDataContract,
                cancellationToken);

            foreach (var other in known?.Items.Where(item => item.Id != computerId) ?? [])
            {
                var name = TerminalText.Clean(string.IsNullOrEmpty(other.Name) ? other.Id : $"{other.Name} ({other.Id})");

                try
                {
                    // 1.5, never this computer's time: its clock says
                    // nothing about the other computer's timestamps.
                    await Delete(httpClient, other.Id, cancellationToken);

                    Console.WriteLine($"Place history removed from the server for {name}.");
                }
                catch (Exception exception) when (exception is HttpRequestException or TimeoutRejectedException)
                {
                    Console.Error.WriteLine($"Could not clear {name}: {TerminalText.Clean(exception.Message)}. Run clear --all-computers again.");

                    cleared = false;
                }
            }

            Console.WriteLine("Other computers clear their local files the next time they sync.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutRejectedException)
        {
            Console.Error.WriteLine($"Could not list the other computers: {TerminalText.Clean(exception.Message)}. Run clear --all-computers again.");

            cleared = false;
        }

        return cleared;
    }

    /// <summary>Turns location on, if there is a user to salt the place hash with.</summary>
    public static bool TurnOn(bool authenticated, string? userId, string? path = null)
    {
        if (!authenticated || userId == null)
        {
            return false;
        }

        Location.SetOn(true, path);

        return true;
    }

    /// <summary>
    /// How long a clear waits for the marker lock.  Held only while the
    /// marker and the local files are rewritten, never across a
    /// request, so a wait this long means something is stuck.
    /// </summary>
    public static readonly TimeSpan ClearLockWait = TimeSpan.FromSeconds(10);

    /// <summary>The marker lock, next to the marker: location-clear.lock.</summary>
    public static string MarkerLockPath(string markerPath) => Path.ChangeExtension(markerPath, ".lock");

    /// <summary>
    /// Takes the marker lock, or null when it was not free within
    /// <paramref name="wait"/>.  Held while the marker is read and
    /// rewritten and the local files are cleared to it: two clears of
    /// the same file at once would each write back what the other
    /// removed, and a confirm or an adoption could overwrite a newer
    /// pending marker, whose delete would then never be sent.  Listen
    /// reads the marker without it.
    /// </summary>
    public static Task<IDisposable?> LockMarker(string markerPath, TimeSpan wait, CancellationToken cancellationToken = default) =>
        SingleInstance.TryAcquire(MarkerLockPath(markerPath), wait, cancellationToken);

    /// <summary>
    /// Clears this computer's place history: the marker first, so that
    /// from then on nothing before it is uploaded whatever happens
    /// below and listen drops what it holds; then the local files; then
    /// the server.  A failed delete leaves the marker pending for sync.
    /// </summary>
    /// <param name="delete">
    /// Deletes on the server from the given time; answers the time the
    /// server's places are cleared from, or null from an API that does
    /// not say.  Null when not logged in.
    /// </param>
    public static async Task<ClearOutcome> ClearComputer(
        uint at,
        Func<uint, CancellationToken, Task<long?>>? delete,
        string folder,
        string markerPath,
        bool listenRunning,
        CancellationToken cancellationToken,
        TimeSpan? lockWait = null)
    {
        var wait = lockWait ?? ClearLockWait;

        uint marked;
        int rewritten;

        using (var held = await LockMarker(markerPath, wait, cancellationToken))
        {
            if (held == null)
            {
                return new ClearOutcome(0, null, Busy: true);
            }

            // Never back: a clock set back must not bring back what a
            // clear already removed.
            marked = Math.Max(Location.ReadClear(markerPath)?.At ?? 0, at);

            Location.WriteClear(new ClearMarker(marked, Pending: true), markerPath);

            // Killed from here until ClearLocal ends, the files it had not
            // reached keep their old points.  None of them is uploaded,
            // sync holds uploads to the marker, but location --name still
            // reads them until the next clear.  That takes a kill within
            // the second or so the rewrite lasts, and costs a name shown
            // for an old place, so it is left as it is.
            rewritten = ClearLocal(marked, folder, listenRunning);
        }

        if (delete == null)
        {
            return new ClearOutcome(rewritten, null);
        }

        long? cleared;

        try
        {
            cleared = await delete(marked, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or HttpIOException or TimeoutRejectedException or JsonException)
        {
            return new ClearOutcome(rewritten, exception.Message);
        }

        // Not confirmed when the lock is busy: the marker stays pending,
        // and sync sends the delete again, which changes nothing.
        if (await ConfirmDelete(marked, cleared, markerPath, folder, listenRunning, wait, cancellationToken) is { } confirmed)
        {
            rewritten += confirmed;
        }

        return new ClearOutcome(rewritten, null);
    }

    /// <summary>
    /// Removes change points before <paramref name="at"/> from every
    /// local file but the one listen may be writing; listen rewrites
    /// that one from memory at its next tick.  Under the marker lock.
    /// </summary>
    public static int ClearLocal(uint at, string? folder = null, bool? listenRunning = null)
    {
        folder ??= Constants.MeasurementsFolder;

        var skip = (listenRunning ?? SingleInstance.IsHeld(SingleInstance.ListenLockPath))
            ? PlaceFiles.Newest(folder)
            : null;

        return PlaceFiles.ClearBefore(folder, at, skip);
    }

    /// <summary>
    /// Records that the server holds nothing before <paramref name="at"/>,
    /// or before <paramref name="cleared"/>, the time the server answered,
    /// when that is later; the local files follow it there.  A newer
    /// clear written meanwhile stays pending: it still needs its own
    /// delete.  Returns the files rewritten, or null when the lock was
    /// not free; the marker is then left as it was.
    /// </summary>
    /// <param name="cleared">From api-version 1.11; null from 1.5, which does not say.</param>
    public static async Task<int?> ConfirmDelete(
        uint at,
        long? cleared,
        string markerPath,
        string folder,
        bool listenRunning,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        // The server's time is never below the one sent, unless its clock
        // is behind this one; then this one is kept.  As with an adopted
        // clear, a time far ahead would drop every place until that day.
        var server = cleared is { } value && value > at && value <= DateTimeOffset.UtcNow.Add(PlaceSync.ClockSkew).ToUnixTimeSeconds()
            ? (uint)Math.Min(value, uint.MaxValue)
            : at;

        using var held = await LockMarker(markerPath, wait, cancellationToken);

        if (held == null)
        {
            return null;
        }

        var current = Location.ReadClear(markerPath);
        var currentAt = current?.At ?? 0;

        var next = current?.At == at
            ? new ClearMarker(server, Pending: false)
            : server > currentAt
                ? new ClearMarker(server, current?.Pending ?? false)
                : current;

        if (next == null || next == current)
        {
            return 0;
        }

        Location.WriteClear(next, markerPath);

        return next.At > currentAt ? ClearLocal(next.At, folder, listenRunning) : 0;
    }

    /// <summary>
    /// Takes a clear made elsewhere, from the summary: the marker moves
    /// up to <paramref name="at"/> and keeps whether a delete of its own
    /// waits, and the local files follow.  Returns the marker after it
    /// and the files rewritten, or null when the lock was not free.
    /// Not adopted when the marker is already as late.
    /// </summary>
    public static async Task<(ClearMarker? Marker, bool Adopted, int Rewritten)?> Adopt(
        uint at,
        string markerPath,
        string folder,
        bool listenRunning,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        using var held = await LockMarker(markerPath, wait, cancellationToken);

        if (held == null)
        {
            return null;
        }

        // Read again under the lock: a clear here may have moved it since.
        var current = Location.ReadClear(markerPath);

        if (at <= (current?.At ?? 0))
        {
            return (current, false, 0);
        }

        var next = new ClearMarker(at, current?.Pending ?? false);

        Location.WriteClear(next, markerPath);

        return (next, true, ClearLocal(at, folder, listenRunning));
    }

    /// <summary>
    /// Clears this computer's places on the server from
    /// <paramref name="at"/>, the time of the clear here, which may be
    /// long before the request when it was cleared offline.  Answers the
    /// time the server's places are cleared from; null from an API before
    /// 1.11, which is asked with 1.5 and clears at its own time.
    /// </summary>
    public static async Task<long?> DeleteOwn(HttpClient httpClient, string computerId, uint at, CancellationToken cancellationToken)
    {
        using var response = await httpClient.DeleteAsync(
            $"/{Uri.EscapeDataString(computerId)}/places?api-version=1.11&at={at.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            await Delete(httpClient, computerId, cancellationToken);

            return null;
        }

        response.EnsureSuccessStatusCode();

        var cleared = await response.Content.ReadFromJsonAsync(
            PlacesSourceGenerationContext.Default.PlacesClearedDataContract,
            cancellationToken);

        return cleared?.PlacesClearedAt;
    }

    /// <summary>
    /// Clears a computer's places on the server at the server's time:
    /// for another computer, whose own clock and timestamps this one's
    /// clock says nothing about, and for an API before 1.11.
    /// </summary>
    public static async Task Delete(HttpClient httpClient, string computerId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.DeleteAsync($"/{Uri.EscapeDataString(computerId)}/places?api-version=1.5", cancellationToken);

        response.EnsureSuccessStatusCode();
    }

    private static string FormatTime(uint seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <param name="Rewritten">Local files rewritten.</param>
/// <param name="Error">Why the server delete failed; null when it succeeded or was not tried.</param>
/// <param name="Busy">The marker lock was not free: nothing was cleared.</param>
public sealed record ClearOutcome(int Rewritten, string? Error, bool Busy = false);
