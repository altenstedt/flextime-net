using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Polly.Timeout;
using Spectre.Console;

namespace Flextime.Daemon;

public class Sync(IHttpClientFactory httpClientFactory, Computer computer)
{
    public enum DayStatus
    {
        Synced,
        LocalOnly,
        CanSync,
        InSync,
        ServerHasMore,
        Refused,
        // Refused on an earlier pass and not sent again: nothing about
        // the day has changed here since.
        StillRefused,
    }

    // The days the server refused, with the local watermark each was
    // refused at.  This instance lives across the passes of a recurring
    // sync, so a day is not sent and logged again every minute: only
    // once its data changes here, or on the next pass over every day.
    private readonly Dictionary<(DateOnly Date, string Zone), (int Count, long Last, long Sum)> refusedDays = new();

    // The same for places.
    private readonly Dictionary<(DateOnly Date, string Zone), (int Count, long Last, long Sum)> refusedPlaceDays = new();

    // A day this old cannot change on this machine any more, so a pass
    // that only wants to notice new local data needs no more than this.
    private const int WindowDays = 7;

    // Only a compare against every day can notice rows the server holds
    // and this machine does not, so the full history is still checked —
    // just not once a minute.
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromDays(1);

    private readonly MeasurementsFormatter formatter = new(TimeSpan.FromMinutes(10), 0);

    // Made on first use: a scheduled run that ends unchanged, before the
    // host is built, has no factory to make one with.
    private HttpClient? client;

    private HttpClient httpClient => client ??= httpClientFactory.CreateClient("ApiHttpClient");

    // Where the data and state live; tests point them elsewhere.
    public string Folder { get; init; } = Constants.MeasurementsFolder;
    public string ReconcilePath { get; init; } = StateFiles.ReconcilePath;
    public string LocationPath { get; init; } = StateFiles.LocationPath;
    public string LocationClearPath { get; init; } = StateFiles.LocationClearPath;
    public Func<bool> ListenRunning { get; init; } = () => SingleInstance.IsHeld(SingleInstance.ListenLockPath);
    public PendingMarks PendingMarks { get; init; } = PendingMarks.Default;

    // Next to the measurements, as the state files are; taken from
    // Folder, so a test that points it elsewhere never writes the real
    // one.
    public string HostnameReportPath
    {
        get => hostnameReportPath ?? Path.Combine(Folder, "..", StateFiles.HostnameReportName);
        init => hostnameReportPath = value;
    }

    private readonly string? hostnameReportPath;

    public string SyncPassPath
    {
        get => syncPassPath ?? Path.Combine(Folder, "..", StateFiles.SyncPassName);
        init => syncPassPath = value;
    }

    private readonly string? syncPassPath;

    // The sign-in, as TokenStorage keeps it: logging in as someone else
    // must not look like nothing changed.
    public string TokenPath
    {
        get => tokenPath ?? Path.Combine(Folder, "..", "user");
        init => tokenPath = value;
    }

    private readonly string? tokenPath;

    // Not-work marks the pause command could not write wait at most this
    // long per pass, so they never hold up the next measurement upload.
    public TimeSpan MarksTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MarksMargin { get; init; } = TimeSpan.FromSeconds(5);

    /// <param name="skipUnchanged">
    /// End without a request when nothing has changed since the last
    /// complete pass, a short while ago; see <see cref="SyncPass"/>.
    /// For the scheduled sync only: one run by hand always asks.
    /// </param>
    public async Task SyncAndPrint(bool skipUnchanged = false)
    {
        var start = taken ?? Begin();
        var (since, started, fingerprint, files) = start;
        var inSync = 0;

        taken = null;

        // Silent: sync-run.txt records the run for the status command, and
        // a line every minute was most of what the sync log held.
        if (skipUnchanged && UnchangedSince(start).HasValue)
        {
            return;
        }

        var complete = await ActOnRemoteStatus(upload: true, day =>
        {
            var (_, line, status, _) = day;

            if (status == DayStatus.InSync)
            {
                // A recurring install runs this once a minute, and by
                // then almost every day is in sync.  Printing them all
                // every pass is what fills the sync log; the count below
                // says they were still checked.
                inSync++;
                return;
            }

            AnsiConsole.WriteLine(TerminalText.Clean(line));
        }, since: since, note: (line, _) => AnsiConsole.WriteLine(TerminalText.Clean(line)), files: files);

        AnsiConsole.WriteLine(since.HasValue
            ? $"{inSync} days in sync since {since.Value:yyyy-MM-dd}."
            : inSync == 1
                ? "1 day in sync."
                : $"{inSync} days in sync.");

        await RetryMarks((line, warning) =>
        {
            complete &= !warning;
            AnsiConsole.WriteLine(TerminalText.Clean(line));
        });

        if (complete && fingerprint != null)
        {
            SyncPass.Record(SyncPassPath, started, fingerprint);
        }
    }

    /// <summary>
    /// What a pass starts from, taken before anything is read: the first
    /// day it compares (null: every day), when it started, a fingerprint
    /// of what it would send (null when none could be taken), and for a
    /// windowed pass the files of the window, listed once for both.
    /// </summary>
    public sealed record Start(DateOnly? Since, DateTimeOffset Started, string? Fingerprint, IReadOnlyList<string>? Files);

    /// <summary>
    /// A start already taken, by the scheduled sync's check before the
    /// host was built; the next pass starts from it rather than listing
    /// the folder again.  Used once.
    /// </summary>
    public Start? Taken
    {
        init => taken = value;
    }

    private Start? taken;

    /// <summary>
    /// When the last complete pass started, if nothing a pass would send
    /// has changed since and nothing else is due; null means a full pass.
    /// The scheduled sync asks this before the host is built, see
    /// <see cref="ScheduledSync"/>, and makes no client to do it.
    /// </summary>
    public DateTimeOffset? UnchangedSince(out Start start)
    {
        start = Begin();

        return UnchangedSince(start);
    }

    // The start is taken before anything is read, so a minute listen
    // writes while this pass runs makes the next fingerprint differ.  The
    // fingerprint covers the window a pass looks at when the full compare
    // is not due, which is the one a skip is decided for; a full pass
    // covers it too.
    private Start Begin()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var since = DueWindow(today);
        var started = DateTimeOffset.UtcNow;
        var window = today.AddDays(-WindowDays);

        List<string>? files;

        try
        {
            files = MeasurementFiles.From(Folder, MeasurementFiles.WindowStart(window));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // No fingerprint, and the pass lists the folder itself.
            files = null;
        }

        var fingerprint = files == null
            ? null
            : SyncPass.Fingerprint(
                files,
                window,
                [LocationPath, LocationClearPath, TokenPath],
                VersionHelper.GetVersion(),
                Constants.ApiUri.ToString(),
                computer.Id);

        return new Start(since, started, fingerprint, since == window ? files : null);
    }

    private DateTimeOffset? UnchangedSince(Start start) =>
        start is { Since: not null, Fingerprint: { } fingerprint } ? MaySkip(fingerprint, start.Started) : null;

    // Whatever else a pass would send that the fingerprint does not
    // cover is asked about here: a waiting mark or a hostname not yet
    // reported today means a full pass.
    private DateTimeOffset? MaySkip(string fingerprint, DateTimeOffset now)
    {
        if (PendingMarks.AnyWaiting)
        {
            return null;
        }

        var hostname = computer.Hostname;

        if (!string.IsNullOrEmpty(hostname) && !HostnameReported(hostname, DateOnly.FromDateTime(now.UtcDateTime)))
        {
            return null;
        }

        return SyncPass.UnchangedSince(SyncPassPath, fingerprint, now);
    }

    /// <summary>
    /// Writes the not-work marks the pause command left for sync.  After
    /// the measurements, which are uploaded by now; time-boxed, and never
    /// throws, so a mark can never hold up or fail an upload.
    /// </summary>
    public async Task RetryMarks(Action<string, bool> note)
    {
        try
        {
            using var timeout = new CancellationTokenSource(MarksTimeout);

            // On another thread, and waited on for no longer than the
            // timeout and a margin: a file operation can block where no
            // token reaches, and a sync stuck here would hold up every
            // upload after it.  A worker left behind is a background
            // thread, so the process still exits.
            await Task.Run(() => PendingMarks.Retry(new MarksWriter(httpClient), DateTimeOffset.UtcNow, note, timeout.Token))
                .WaitAsync(MarksTimeout + MarksMargin);
        }
        catch (Exception exception)
        {
            try
            {
                note($"Not-work marks wait for the next sync: {TerminalText.Clean(exception.Message)}", true);
            }
            catch
            {
                // Nothing more to do.
            }
        }
    }

    public async Task SyncAndLog(ILogger logger)
    {
        await ActOnRemoteStatus(upload: true, day =>
        {
            var (_, line, status, _) = day;

            switch (status)
            {
                case DayStatus.InSync:
                    // Logging every day as in sync on every pass would be noise.
                    break;

                case DayStatus.StillRefused:
                    // Warned about when it was refused.
                    logger.LogDebug("{Line}", TerminalText.Clean(line));
                    break;

                case DayStatus.ServerHasMore:
                case DayStatus.Refused:
                    logger.LogWarning("{Line}", TerminalText.Clean(line));
                    break;

                default:
                    logger.LogInformation("{Line}", TerminalText.Clean(line));
                    break;
            }
        }, since: DueWindow(), note: Note);

        await RetryMarks(Note);

        void Note(string line, bool warning)
        {
            if (warning)
            {
                logger.LogWarning("{Line}", TerminalText.Clean(line));
            }
            else
            {
                logger.LogInformation("{Line}", TerminalText.Clean(line));
            }
        }
    }

    // Null when the whole history is due to be compared again, otherwise
    // the first day the next pass needs to look at.
    private DateOnly? DueWindow() => DueWindow(DateOnly.FromDateTime(DateTime.Today));

    private DateOnly? DueWindow(DateOnly today)
    {
        var last = StateFiles.TryRead(ReconcilePath) is [var text, ..]
                   && RoundTrip.TryParse(text, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

        return DueWindow(last, DateTimeOffset.UtcNow, today);
    }

    /// <summary>
    /// Split from reading the stamp so the decision can be tested without
    /// a file.  A missing stamp reads as <see cref="DateTimeOffset.MinValue"/>,
    /// which is always due.
    /// </summary>
    public static DateOnly? DueWindow(DateTimeOffset last, DateTimeOffset now, DateOnly today)
    {
        // A stamp ahead of now was written by a clock that was wrong at
        // the time.  Left to age it never becomes due again, so the full
        // compare would stop for as long as the stamp stays ahead — and
        // windowed passes would keep succeeding, so nothing would look
        // broken.  Treat it as due instead.
        if (last > now || now - last >= ReconcileInterval)
        {
            return null;
        }

        return today.AddDays(-WindowDays);
    }

    // One day compared with the server.  Waiting is the oldest local
    // timestamp the server does not have yet, in Unix seconds, when
    // that can be told from the watermark.
    public record DayResult(DateOnly Date, string Line, DayStatus Status, long? Waiting = null);

    // Every local day against the server, oldest first.  Nothing is
    // uploaded.
    public async Task<List<DayResult>> Compare(CancellationToken cancellationToken = default)
    {
        var days = new List<DayResult>();

        await ActOnRemoteStatus(upload: false, day => days.Add(day with { Line = TerminalText.Clean(day.Line) }),
            cancellationToken: cancellationToken);

        return days;
    }

    // Places are synced once location has ever been turned on or off —
    // only then can the files hold any, and after off they still need
    // uploading — or while a clear waits for the server.  Otherwise
    // every request is what it was before places existed, and no file
    // is read twice to find out.
    private bool PlacesActive() =>
        Location.WasEverSet(LocationPath)
        || Location.ReadClear(LocationClearPath)?.Pending == true;

    private async Task<SummaryDataContract?> GetSummary(string version, DateOnly? since,
        CancellationToken cancellationToken = default) =>
        await httpClient.GetFromJsonAsync(
            SummaryUri(version, since),
            SummarySourceGenerationContext.Default.SummaryDataContract,
            cancellationToken);

    private string SummaryUri(string version, DateOnly? since) =>
        since.HasValue
            ? $"/{Uri.EscapeDataString(computer.Id!)}/summary?api-version={version}&since={since.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : $"/{Uri.EscapeDataString(computer.Id!)}/summary?api-version={version}";

    // The 1.5 summary is the 1.4 one with place watermarks.  An API
    // without it answers 400 or 404; activity then syncs from 1.4 and
    // places wait for the next round.
    private async Task<(SummaryDataContract? summary, bool places)> GetPlacesSummary(DateOnly? since, Action<string, bool> note)
    {
        using var response = await httpClient.GetAsync(SummaryUri("1.5", since));

        if (response.IsSuccessStatusCode)
        {
            return (await response.Content.ReadFromJsonAsync(SummarySourceGenerationContext.Default.SummaryDataContract), true);
        }

        note($"Places not synced, trying again next sync: the server answered {(int)response.StatusCode} to api-version 1.5.", true);

        return (await GetSummary("1.4", since), false);
    }

    // The hostname this process last had taken, and the day; the server
    // moves the day it was last seen at most once a day, so asking more
    // often than that only costs requests.  Kept on disk as well, for
    // the scheduled sync, which is a new process every time; here too, so
    // a recurring sync that cannot write the file still asks once a day.
    private (string Hostname, DateOnly Day)? reported;

    private bool HostnameReported(string hostname, DateOnly today) =>
        reported == (hostname, today) || HostnameReport.Reported(HostnameReportPath, hostname, today);

    private void RecordHostname(string hostname, DateOnly today)
    {
        reported = (hostname, today);

        HostnameReport.Write(HostnameReportPath, hostname, today);
    }

    // The hostname, read live, goes to the server, which decides whether
    // it is worth a write; a renamed machine is known by its new hostname
    // after one pass.  The name the user gives the computer belongs to
    // the server and is never sent from here.  An API from before 1.7
    // takes the hostname the old way, as the name, and only when the
    // summary says it holds something else.  A failure is noted and the
    // pass goes on: the activity matters more than a hostname.
    private async Task ReportHostname(string? held, Action<string, bool> note)
    {
        var hostname = computer.Hostname;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        if (string.IsNullOrEmpty(hostname) || HostnameReported(hostname, today))
        {
            return;
        }

        var path = $"/{Uri.EscapeDataString(computer.Id!)}";

        try
        {
            using var response = await httpClient.PutAsJsonAsync(
                $"{path}/hostname?api-version=1.7", hostname, StringSourceGenerationContext.Default.String);

            if (response.IsSuccessStatusCode)
            {
                RecordHostname(hostname, today);

                return;
            }

            if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
            {
                note($"Hostname not sent, trying again next sync: the server answered {(int)response.StatusCode}.", true);

                return;
            }

            if (held != hostname)
            {
                using var legacy = await httpClient.PatchAsJsonAsync(
                    $"{path}/name", hostname, StringSourceGenerationContext.Default.String);

                if (!legacy.IsSuccessStatusCode)
                {
                    note($"Hostname not sent, trying again next sync: the server answered {(int)legacy.StatusCode}.", true);

                    return;
                }
            }

            RecordHostname(hostname, today);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutRejectedException)
        {
            note($"Hostname not sent, trying again next sync: {exception.Message}", true);
        }
    }

    // True when the pass was complete: every local file read, nothing
    // warned about.  A refused day is complete; the server would say the
    // same again.  Files, when given, are the window's, listed as the
    // pass started, and not listed again.
    private async Task<bool> ActOnRemoteStatus(bool upload, Action<DayResult> output,
        DateOnly? since = null, Action<string, bool>? note = null, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? files = null)
    {
        var complete = true;
        var outer = note ?? ((_, _) => { });

        note = (line, warning) =>
        {
            complete &= !warning;
            outer(line, warning);
        };

        var places = upload && PlacesActive();

        // Set once the server refuses this computer, for the rest of the
        // pass.
        var computerRefused = false;

        SummaryDataContract? remoteSummary;

        if (places)
        {
            (remoteSummary, places) = await GetPlacesSummary(since, note);
        }
        else
        {
            remoteSummary = await GetSummary("1.4", since, cancellationToken);
        }

        if (upload)
        {
            await ReportHostname(remoteSummary?.Name, note);
        }

        // A windowed pass compares only days from since on, so only the
        // files that can hold those are opened; a full pass reads all.
        var localByDates = Reader.ReadWindow(Folder, since, () => complete = false, files);

        // (Date, Zone) is unique in the response — the server stores one
        // row per day and zone — so a dictionary probes each group in
        // constant time.  Should a response repeat one anyway, the first
        // is kept rather than failing every pass.
        var remoteByKey = new Dictionary<(DateOnly, string), SummaryItemDataContract>();

        foreach (var item in remoteSummary?.Items ?? [])
        {
            remoteByKey.TryAdd((item.Date, item.Zone), item);
        }

        // A windowed summary knows nothing about days before it, so those
        // days must not be compared against it: every one of them would
        // look missing and be uploaded again on every pass.
        var dates = localByDates
            .Where(item => !since.HasValue || item.Key >= since.Value);

        foreach (var date in dates)
        {
            var summary = formatter.SummarizeDay(date.Value.list.ToArray());

            // Compared per zone, mirroring the storage rows.  A matching
            // watermark — the same number of distinct timestamps, the
            // same last one, and the same sum — is taken to mean the
            // server holds the day.  Sets agreeing on all three can
            // still differ in principle, but only by trading multiple
            // timestamps that cancel out exactly.
            var stale = new List<(IGrouping<string, MeasurementWithZone> Measurements, (int, long, long) Watermark)>();
            var serverHasMore = false;
            var known = false;
            long? waiting = null;

            foreach (var byZone in date.Value.list.GroupBy(item => item.Zone))
            {
                var timestamps = byZone
                    .Select(item => item.Measurement.Timestamp)
                    .Distinct()
                    .Order()
                    .ToArray();

                var match = remoteByKey.GetValueOrDefault((date.Key, byZone.Key));

                known |= match != null;

                var sum = timestamps.Sum(item => (long)item);

                if (match != null && match.Count == timestamps.Length && match.Last == timestamps[^1]
                    && match.Sum == sum)
                {
                    refusedDays.Remove((date.Key, byZone.Key));
                    continue;
                }

                if (match != null && match.Count > timestamps.Length && match.Last >= timestamps[^1])
                {
                    // The server holds more than this machine: local
                    // files restored from an older backup, a reused
                    // computer id, or rows the old client uploaded with
                    // the whole day under one zone.  Uploading cannot
                    // reconcile that — the merge only adds — so say so
                    // instead of re-uploading forever.
                    serverHasMore = true;
                    continue;
                }

                // The server's watermark covers up to its last; anything
                // newer is what an upload would add.
                foreach (var timestamp in timestamps)
                {
                    if (match == null || (long)timestamp > match.Last)
                    {
                        waiting = waiting is { } before ? Math.Min(before, (long)timestamp) : (long)timestamp;
                        break;
                    }
                }

                stale.Add((byZone, (timestamps.Length, timestamps[^1], sum)));
            }

            void Output(string line, DayStatus status) => output(new DayResult(date.Key, line, status, waiting));

            if (stale.Count == 0)
            {
                Output(
                    serverHasMore
                        ? $"{summary} [server has more]"
                        : $"{summary} [in sync]",
                    serverHasMore ? DayStatus.ServerHasMore : DayStatus.InSync);
            }
            else if (upload)
            {
                // The whole day is sent; the server merge is idempotent,
                // so anything it already holds is deduplicated there.
                var refused = new List<string>();
                var held = 0;

                foreach (var (byZone, watermark) in stale)
                {
                    var key = (date.Key, byZone.Key);

                    // Refused before with this very data: the server would
                    // say the same again.  A pass over every day asks once
                    // more, in case what made it refuse has changed.
                    if (computerRefused
                        || (since is not null && refusedDays.TryGetValue(key, out var before) && before == watermark))
                    {
                        held++;
                        continue;
                    }

                    var (refusal, computerWide) = await Upload(byZone.Key, [.. byZone]);

                    if (refusal == null)
                    {
                        refusedDays.Remove(key);
                        continue;
                    }

                    refused.Add(refusal);
                    refusedDays[key] = watermark;

                    if (computerWide)
                    {
                        // Every day would get the same answer: the rest
                        // are not sent this pass, and nor are places.
                        computerRefused = true;
                        note($"The server refused this computer ({refusal}); other days are not sent until the next pass.", true);
                    }
                }

                // A refused zone is left as it was, so its watermark still
                // differs and a later pass tries it again; the days after
                // it are not held back by it.
                if (refused.Count == 0 && held > 0)
                {
                    Output($"{summary} [refused earlier, not sent]", DayStatus.StillRefused);
                }
                else if (refused.Count == 0)
                {
                    Output($"{summary} [synced]", DayStatus.Synced);
                }
                else
                {
                    Output(
                        refused.Count == stale.Count
                            ? $"{summary} [refused {string.Join(", ", refused)}]"
                            : $"{summary} [partly synced, refused {string.Join(", ", refused)}]",
                        DayStatus.Refused);
                }
            }
            else if (known)
            {
                Output($"{summary} [can sync]", DayStatus.CanSync);
            }
            else
            {
                Output($"{summary} [local only]", DayStatus.LocalOnly);
            }
        }

        if (places && !computerRefused)
        {
            // After the activity, which is uploaded by now whatever
            // happens to the places.  Not for a computer the server
            // refused: places would be stored for a computer it does not
            // keep.
            await new PlaceSync(httpClient, computer.Id!, Folder, LocationClearPath, ListenRunning(), refusedPlaceDays)
                .Run(remoteSummary?.PlacesClearedAt, remoteByKey, since, note, files, refused: line => outer(line, true));
        }

        if (upload && since is null)
        {
            // Only a pass over every day proves the whole history was
            // compared, so only that one moves the reconcile stamp.  A
            // refused day does not stop it: the server would refuse it
            // again on every pass until something changes.
            StateFiles.Replace(ReconcilePath, DateTimeOffset.UtcNow.ToString("O"));
        }

        return complete;
    }

    // Null when the server took the upload, otherwise what it said, and
    // whether the refusal is of this computer rather than of the day.  A
    // refusal comes back; anything else throws and ends the pass.
    private async Task<(string? Refusal, bool ComputerWide)> Upload(string zone, List<MeasurementWithZone> measurements)
    {
        var payload = new MeasurementsDataContract(
            zone,
            measurements
                .Select(item => new MeasurementDataContract((int)item.Measurement.Kind, item.Measurement.Timestamp))
                .ToArray());

        using var response = await httpClient.PatchAsJsonAsync(
            $"/{Uri.EscapeDataString(computer.Id!)}",
            payload,
            MeasurementsSourceGenerationContext.Default.MeasurementsDataContract);

        if (!IsRefusal(response.StatusCode))
        {
            response.EnsureSuccessStatusCode();

            return (null, false);
        }

        var reason = Reason(await response.Content.ReadAsStringAsync());

        return (
            reason == null
                ? $"{zone} {(int)response.StatusCode}"
                : $"{zone} {(int)response.StatusCode}: {reason}",
            IsComputerRefusal(response.StatusCode));
    }

    /// <summary>
    /// A refusal of the computer, not of one day: 422 is the server
    /// keeping no more computers for the user, the same answer for every
    /// day this computer sends.
    /// </summary>
    public static bool IsComputerRefusal(HttpStatusCode status) =>
        status == HttpStatusCode.UnprocessableEntity;

    /// <summary>
    /// Whether the server refused what was sent rather than the request:
    /// a zone it does not know, a row it would overfill, a computer too
    /// many.  Sending the same day again gets the same answer, so it is
    /// skipped and the pass goes on.  A sign-in problem (401), no right
    /// to write (403, the same for every day), a timeout (408), being
    /// told to slow down (429) and every 5xx are worth trying again
    /// later instead, and end the pass.
    /// </summary>
    public static bool IsRefusal(HttpStatusCode status) =>
        (int)status is >= 400 and < 500
        && status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    private const int MaxReasonLength = 80;

    /// <summary>
    /// A short reason from a refusal's body, if it has one: the detail or
    /// title of a problem document, otherwise its first line.
    /// </summary>
    public static string? Reason(string? body)
    {
        var text = body?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(text);

                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var name in (string[])["detail", "title"])
                    {
                        if (document.RootElement.TryGetProperty(name, out var value)
                            && value.ValueKind == JsonValueKind.String
                            && value.GetString()?.Trim() is { Length: > 0 } found)
                        {
                            text = found;
                            break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON after all; the text is the reason.
            }
        }

        text = text.Split('\n')[0].Trim();

        return text.Length > MaxReasonLength ? $"{text[..(MaxReasonLength - 3)]}..." : text;
    }
}

// The place fields come with api-version 1.5 and read as zero (null)
// from 1.4, or when a (date, zone) has no places.
public record SummaryItemDataContract(
    DateOnly Date,
    string Zone,
    int Count,
    long Last,
    long Sum,
    int PlacesCount = 0,
    long PlacesLast = 0,
    long PlacesSum = 0);

public record SummaryDataContract(string? Name, SummaryItemDataContract[] Items, long? PlacesClearedAt = null);

internal record MeasurementDataContract(int Kind, long Timestamp);
internal record MeasurementsDataContract(string Zone, MeasurementDataContract[] Items);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string))]
internal partial class StringSourceGenerationContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SummaryDataContract))]
internal partial class SummarySourceGenerationContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MeasurementsDataContract))]
internal partial class MeasurementsSourceGenerationContext : JsonSerializerContext;
