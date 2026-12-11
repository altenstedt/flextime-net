using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Polly.Timeout;

namespace Flextime.Daemon;

/// <summary>
/// Uploads place change points (api-version 1.5), after the activity.
/// Never in the way of the activity: every failure — an API without
/// 1.5, Key Vault unable to key a router, no network — is reported and
/// tried again next sync.
/// </summary>
/// <param name="refusedDays">
/// The days the server refused, with the watermark each was refused at;
/// kept by the caller across the passes of a recurring sync, as for the
/// activity.
/// </param>
public sealed class PlaceSync(
    HttpClient httpClient,
    string computerId,
    string folder,
    string markerPath,
    bool listenRunning,
    IDictionary<(DateOnly Date, string Zone), (int Count, long Last, long Sum)>? refusedDays = null)
{
    private readonly IDictionary<(DateOnly Date, string Zone), (int Count, long Last, long Sum)> refusedDays =
        refusedDays ?? new Dictionary<(DateOnly Date, string Zone), (int Count, long Last, long Sum)>();

    /// <summary>The most change points the API takes in one request.</summary>
    public const int MaxItems = 1000;

    /// <summary>How far ahead of this clock the server's may run.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromDays(1);

    /// <param name="placesClearedAt">When the server's place history was last cleared, from the summary.</param>
    /// <param name="remote">The summary items by (date, zone).</param>
    /// <param name="since">First day to compare; null compares every day.</param>
    /// <param name="note">Reports a line; true for a warning.</param>
    /// <param name="files">The window's files, when the pass has listed them already.</param>
    /// <param name="refused">
    /// Reports a day the server refused: a warning, but one that leaves
    /// the pass complete, as a refused activity day does, since the
    /// server would say the same again.  Without it, a warning note.
    /// </param>
    public async Task Run(
        long? placesClearedAt,
        IReadOnlyDictionary<(DateOnly Date, string Zone), SummaryItemDataContract> remote,
        DateOnly? since,
        Action<string, bool> note,
        IReadOnlyList<string>? files = null,
        Action<string>? refused = null)
    {
        refused ??= line => note(line, true);

        try
        {
            var marker = Location.ReadClear(markerPath);

            if (marker is { Pending: true })
            {
                // A clear the server has not confirmed comes first: until
                // it has, an upload could not be told from history.  Sent
                // at the marker's time, which a clear made offline keeps:
                // at the time of the request, it would also drop what was
                // recorded in between.
                var cleared = await LocationClient.DeleteOwn(httpClient, computerId, marker.At, CancellationToken.None);

                if (await Marker(note, () => LocationClient.ConfirmDelete(marker.At, cleared, markerPath, folder, listenRunning, LockWait)) == null)
                {
                    return;
                }

                note("Place history removed from the server.", false);

                marker = Location.ReadClear(markerPath);

                if (marker is { Pending: true })
                {
                    // Cleared again here meanwhile: that clear's delete
                    // comes first, next sync.
                    note("Places not synced: a newer clear waits for the server, trying again next sync.", true);

                    return;
                }
            }

            var floor = marker?.At ?? 0u;

            if (placesClearedAt > DateTimeOffset.UtcNow.Add(ClockSkew).ToUnixTimeSeconds())
            {
                // Adopted, it would be the floor for listen and sync
                // alike, and every place point from now on would be
                // dropped until that day came.
                note("Place history clear time is in the future; ignored.", true);

                placesClearedAt = null;
            }

            if (placesClearedAt is { } serverCleared && serverCleared > floor)
            {
                // Cleared from another computer: clear here too, so this
                // one neither shows nor uploads what it held before.
                var at = (uint)Math.Min(serverCleared, uint.MaxValue);

                if (await Marker(note, () => LocationClient.Adopt(at, markerPath, folder, listenRunning, LockWait)) is not { } adopted)
                {
                    return;
                }

                // Moved by a clear here meanwhile, the marker may already
                // be past it; then there was nothing to take.
                if (adopted.Adopted)
                {
                    note($"Place history was cleared on {FormatTime(at)}; removed from {adopted.Rewritten} local files.", false);
                }

                if (adopted.Marker is { Pending: true })
                {
                    note("Places not synced: a newer clear waits for the server, trying again next sync.", true);

                    return;
                }

                floor = Math.Max(floor, adopted.Marker?.At ?? 0);
            }

            var groups = PlaceFiles.Read(folder, From(since), files)
                .Where(item => item.Place.Timestamp >= floor)
                .GroupBy(item => (Date: DateOnly.FromDateTime(item.Timestamp.Date), item.Zone))
                .Where(group => !since.HasValue || group.Key.Date >= since.Value)
                .OrderBy(group => group.Key.Date)
                .ThenBy(group => group.Key.Zone, StringComparer.Ordinal);

            foreach (var group in groups)
            {
                // The server keeps one router per timestamp, the first it
                // was given; so does this.
                var points = group
                    .DistinctBy(item => item.Place.Timestamp)
                    .OrderBy(item => item.Place.Timestamp)
                    .Select(item => item.Place)
                    .ToArray();

                var count = points.Length;
                var last = (long)points[^1].Timestamp;
                var sum = points.Sum(item => (long)item.Timestamp);

                var match = remote.GetValueOrDefault(group.Key);

                if (match != null && match.PlacesCount == count && match.PlacesLast == last && match.PlacesSum == sum)
                {
                    refusedDays.Remove(group.Key);

                    continue;
                }

                if (match != null && match.PlacesCount > count && match.PlacesLast >= last)
                {
                    // Uploading only adds; it cannot make the server hold
                    // less, as with activity.
                    continue;
                }

                // Refused before with this very data: the server would say
                // the same again.  A pass over every day asks once more,
                // in case what made it refuse has changed.
                var watermark = (count, last, sum);

                if (since is not null && refusedDays.TryGetValue(group.Key, out var before) && before == watermark)
                {
                    continue;
                }

                string? refusal = null;
                var computerWide = false;

                foreach (var chunk in points.Chunk(MaxItems))
                {
                    var payload = new PlacesDataContract(
                        group.Key.Zone,
                        chunk.Select(item => new PlaceDataContract(
                                item.Timestamp,
                                item.Router == 0 ? null : Location.Hex(item.Router),
                                item.Flags,
                                // The API refuses the whole request over a
                                // bad hint; a file may hold anything.
                                item.Router != 0 && PlaceHints.IsHint(item.Hint) ? item.Hint : null))
                            .ToArray());

                    using var response = await httpClient.PatchAsJsonAsync(
                        $"/{Uri.EscapeDataString(computerId)}/places?api-version=1.5",
                        payload,
                        PlacesSourceGenerationContext.Default.PlacesDataContract);

                    // A day the server refuses, like a row it would
                    // overfill, is skipped and the pass goes on to the
                    // next: one day must not hold back every day after
                    // it.  Everything else is tried again next sync.
                    if (Sync.IsRefusal(response.StatusCode))
                    {
                        var reason = Sync.Reason(await response.Content.ReadAsStringAsync());

                        refusal = reason == null
                            ? $"{(int)response.StatusCode}"
                            : $"{(int)response.StatusCode}: {reason}";
                        computerWide = Sync.IsComputerRefusal(response.StatusCode);

                        break;
                    }

                    response.EnsureSuccessStatusCode();
                }

                if (refusal != null)
                {
                    refusedDays[group.Key] = watermark;

                    if (computerWide)
                    {
                        note($"Places not synced: the server refused this computer ({refusal}).", true);

                        return;
                    }

                    refused($"{group.Key.Date:yyyy-MM-dd} {group.Key.Zone}: places refused ({refusal}), sent again when they change");

                    continue;
                }

                refusedDays.Remove(group.Key);

                note(count == 1
                    ? $"{group.Key.Date:yyyy-MM-dd} {group.Key.Zone}: 1 place change [synced]"
                    : $"{group.Key.Date:yyyy-MM-dd} {group.Key.Zone}: {count} place changes [synced]", false);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or HttpIOException or TimeoutRejectedException or JsonException)
        {
            note($"Places not synced, trying again next sync: {exception.Message}", true);
        }
    }

    /// <summary>
    /// How long a sync waits for the marker lock: a clear holds it for
    /// as long as it rewrites the local files, and sync tries again next
    /// pass anyway.
    /// </summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    // A marker that cannot be locked or written ends the places for this
    // pass, with a warning, so it is not counted complete; the activity
    // is uploaded by now, and the next pass tries it all again.  Null
    // when it ended them.
    private static async Task<T?> Marker<T>(Action<string, bool> note, Func<Task<T?>> change) where T : struct
    {
        try
        {
            if (await change() is { } changed)
            {
                return changed;
            }

            note("Places not synced: the clear marker is in use, trying again next sync.", true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            note($"Places not synced: the clear marker could not be written, trying again next sync: {exception.Message}", true);
        }

        return null;
    }

    /// <summary>
    /// Where reading starts for a window from <paramref name="since"/>
    /// (<see cref="MeasurementFiles.WindowStart"/>); the file in effect
    /// then comes along too.
    /// </summary>
    public static DateTime? From(DateOnly? since) => MeasurementFiles.WindowStart(since);

    private static string FormatTime(uint seconds) =>
        DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <param name="Router">The client hash as 12 hex characters; null when no router was found.</param>
/// <param name="Hint">
/// The network's DNS domain, with the first change point for a router;
/// left out when there is none, so a request without hints is what it
/// was before them.  An API before hints ignores it: it binds with the
/// System.Text.Json defaults, which skip unknown members.
/// </param>
public record PlaceDataContract(
    long Timestamp,
    string? Router,
    uint Flags,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null);

public record PlacesDataContract(string Zone, PlaceDataContract[] Items);

/// <param name="PlacesClearedAt">The time the server's places are cleared from, in seconds: the answer to a clear from api-version 1.11.</param>
public record PlacesClearedDataContract(long PlacesClearedAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PlacesDataContract))]
[JsonSerializable(typeof(PlacesClearedDataContract))]
internal partial class PlacesSourceGenerationContext : JsonSerializerContext;
