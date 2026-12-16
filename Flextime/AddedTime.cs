using System.Text.Json;

namespace Flextime;

/// <summary>
/// Time the user added to a day by hand in the web client: an earlier
/// start, a later end, and stretches in the day's gaps, in seconds of
/// the day in the day's own zone.  Either time may be missing, and a
/// day may have no ranges.
/// </summary>
public sealed record AddedDay(double? Started, double? Ended, IReadOnlyList<MarkRange> Ranges);

/// <summary>
/// The time added by hand, per day.  It counts as measured time does: it
/// joins the day's blocks, the idle limit bridges the gaps beside it, and
/// a mark takes it out.  A sum that left it out would disagree with the
/// day the user read in the web.
/// </summary>
public sealed class AddedTime(IReadOnlyDictionary<DateOnly, AddedDay> days)
{
    private const double Day = 86_400;

    public static AddedTime Empty { get; } = new(new Dictionary<DateOnly, AddedDay>());

    public IReadOnlyDictionary<DateOnly, AddedDay> Days { get; } = days;

    public AddedDay? On(DateOnly date) => Days.GetValueOrDefault(date);

    /// <summary>
    /// Reads the added rows of the server's <c>days</c> (api-version
    /// 1.10) the way the web's decoder does: any shape it would refuse is
    /// refused here, since a day read differently would be counted
    /// differently.
    /// </summary>
    public static AddedTime Decode(JsonElement days)
    {
        var added = new Dictionary<DateOnly, AddedDay>();

        foreach (var (date, name, value) in DayItems.Values(days, "added"))
        {
            added[date] = DecodeDay(name, value);
        }

        return new AddedTime(added);
    }

    private static AddedDay DecodeDay(string name, JsonElement stored)
    {
        if (stored.ValueKind != JsonValueKind.Object)
        {
            throw new IdlePolicyException($"The added time on {name} is not a shape this version knows.");
        }

        double? started = null;
        double? ended = null;
        var ranges = new List<MarkRange>();

        if (stored.TryGetProperty("started", out var startedElement))
        {
            started = Second(name, startedElement);
        }

        if (stored.TryGetProperty("ended", out var endedElement))
        {
            ended = Second(name, endedElement);
        }

        if (stored.TryGetProperty("ranges", out var rangesElement))
        {
            if (rangesElement.ValueKind != JsonValueKind.Array)
            {
                throw new IdlePolicyException($"The added time on {name} is not a shape this version knows.");
            }

            foreach (var range in rangesElement.EnumerateArray())
            {
                if (range.ValueKind != JsonValueKind.Object
                    || !range.TryGetProperty("from", out var fromElement)
                    || !range.TryGetProperty("to", out var toElement))
                {
                    throw new IdlePolicyException($"The added time on {name} is not a shape this version knows.");
                }

                var from = Second(name, fromElement);
                var to = Second(name, toElement);

                if (from >= to)
                {
                    throw new IdlePolicyException($"The added time on {name} is not a shape this version knows.");
                }

                // Kept as stored, not merged: the count takes out what
                // an earlier range already added.
                ranges.Add(new MarkRange(from, to));
            }
        }

        return new AddedDay(started, ended, ranges);
    }

    private static double Second(string name, JsonElement element) =>
        element.ValueKind == JsonValueKind.Number
        && element.TryGetDouble(out var value)
        && value is >= 0 and <= Day
            ? value
            : throw new IdlePolicyException($"The added time on {name} is not a shape this version knows.");

    /// <summary>
    /// The pieces added to a day, in Unix seconds, as the web's
    /// declaredSpans finds them: a started time before the day's first
    /// measurement adds the time up to it, an ended time after its last
    /// adds the time from it, and a range adds only what lies outside the
    /// measured blocks and the pieces already added, so no second counts
    /// twice.  The blocks are the measured ones, bridged at the day's
    /// limit and before any mark, never the day with the added time in
    /// it: a range edited in place must be cut against what was measured,
    /// not against itself.
    /// </summary>
    /// <remarks>
    /// <paramref name="first"/> and <paramref name="last"/> are the raw
    /// first and last measurement, before marks and bridging, so a marked
    /// first block still ends Started where it began.  The caller passes
    /// the day of every computer here when it counts only some of them,
    /// since added time belongs to the user and not to a computer.
    /// Seconds of the day become instants from <paramref name="first"/>,
    /// as the web places them, so a day that crosses a change to or from
    /// summer time can land an hour off.
    /// </remarks>
    public static List<(double Start, double End)> Spans(
        IReadOnlyList<(double Start, double End)> blocks,
        DateTimeOffset first,
        DateTimeOffset last,
        AddedDay? day)
    {
        if (day == null)
        {
            return [];
        }

        static double Instant(DateTimeOffset timestamp) => (timestamp - DateTimeOffset.UnixEpoch).TotalSeconds;

        var start = Instant(first);
        var end = Instant(last);
        var firstOfDay = first.TimeOfDay.TotalSeconds;
        var lastOfDay = firstOfDay + end - start;

        double At(double seconds) => start + seconds - firstOfDay;

        var spans = new List<(double Start, double End)>();

        if (day.Started is { } started && started < firstOfDay)
        {
            spans.Add((At(Math.Max(0, started)), start));
        }

        if (day.Ended is { } ended && ended > lastOfDay)
        {
            spans.Add((end, At(Math.Min(Day, ended))));
        }

        foreach (var range in day.Ranges)
        {
            List<(double Start, double End)> pieces = [(At(Math.Max(0, range.From)), At(Math.Min(Day, range.To)))];

            foreach (var taken in blocks.Concat(spans).ToList())
            {
                var cut = new List<(double Start, double End)>();

                foreach (var piece in pieces)
                {
                    if (taken.End <= piece.Start || taken.Start >= piece.End)
                    {
                        cut.Add(piece);

                        continue;
                    }

                    if (taken.Start > piece.Start)
                    {
                        cut.Add((piece.Start, taken.Start));
                    }

                    if (taken.End < piece.End)
                    {
                        cut.Add((taken.End, piece.End));
                    }
                }

                pieces = cut;
            }

            spans.AddRange(pieces.Where(piece => piece.End > piece.Start));
        }

        spans.Sort();

        return spans;
    }
}
