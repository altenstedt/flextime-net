namespace Flextime;

/// <summary>
/// A day as the web client's day list shows it: the range its row
/// prints, the work it sums, whether the reader changed the day (the
/// row's dot), and whether the whole day is marked as not work.
/// </summary>
public sealed record CountedDay(
    DateOnly Date,
    string Zone,
    DateTimeOffset Start,
    DateTimeOffset End,
    TimeSpan Work,
    bool Custom,
    bool NotWork);

/// <summary>
/// The first and last measurement of a date on every computer, which
/// the time added by hand is anchored at when only some are counted.
/// </summary>
public readonly record struct DayEdges(DateTimeOffset First, DateTimeOffset Last);

/// <summary>
/// The web client's arithmetic for one day, shared by the commands that
/// must give the numbers the user read there.  The steps are the web's,
/// in its order: the idle profile the day runs on, the measured blocks
/// bridged at that profile, the time added by hand joined to them as
/// more activity and bridged again, and the time marked as not work
/// taken out of the whole.
/// </summary>
public static class DayCount
{
    /// <summary>The idle limit used when the user has stored no profiles, as in the web.</summary>
    public const int DefaultIdle = 10;

    /// <summary>
    /// The idle limit a day runs on, by the time of day a gap begins:
    /// the day's curve, or without stored profiles the flat limit, which
    /// is what the web's default profile is.  The flat limit is taken as
    /// given, not held to a curve's bounds, so a limit typed on the
    /// command line means what it says.
    /// </summary>
    public static Func<DateTimeOffset, TimeSpan> LimitFor(IdlePolicy? policy, int flat, DateOnly date, DayOfWeek weekday)
    {
        if (policy?.For(date, weekday) is { } profile)
        {
            return at => profile.LimitAt(at.TimeOfDay);
        }

        var limit = TimeSpan.FromMinutes(flat);

        return _ => limit;
    }

    /// <summary>
    /// The timestamps of a row, read in its zone and in order.  The date
    /// they belong to is the date of the first one, as the web files it.
    /// </summary>
    public static DateTimeOffset[] Read(IEnumerable<long> timestamps, TimeZoneInfo zone) =>
        timestamps
            .Select(item => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(item), zone))
            .OrderBy(item => item)
            .ToArray();

    /// <summary>
    /// The measurements bridged where a gap is no longer than the limit
    /// in force where it begins: the web's blocks, in Unix seconds.
    /// </summary>
    public static List<(double Start, double End)> Blocks(
        IReadOnlyList<DateTimeOffset> timestamps,
        Func<DateTimeOffset, TimeSpan> limitAt)
    {
        var blocks = new List<(double Start, double End)>();

        for (var i = 0; i < timestamps.Count; i++)
        {
            var at = Seconds(timestamps[i]);

            if (i > 0 && timestamps[i] - timestamps[i - 1] <= limitAt(timestamps[i - 1]))
            {
                blocks[^1] = (blocks[^1].Start, at);
            }
            else
            {
                blocks.Add((at, at));
            }
        }

        return blocks;
    }

    /// <summary>
    /// One row of the web's day list.  The timestamps are one item of
    /// the server's answer, read in its zone; null when the web would
    /// not list it.  <paramref name="edges"/> is the date on every
    /// computer, for a count of only some of them; without it the
    /// timestamps' own first and last are the day's.
    /// </summary>
    public static CountedDay? Day(
        string zoneName,
        IReadOnlyList<DateTimeOffset> timestamps,
        IdlePolicy? policy,
        int flat,
        Marks marks,
        AddedTime added,
        DayEdges? edges = null)
    {
        if (timestamps.Count < 2)
        {
            return null;
        }

        var date = DateOnly.FromDateTime(timestamps[0].Date);
        var limitAt = LimitFor(policy, flat, date, timestamps[0].DayOfWeek);
        var own = policy?.Overrides.ContainsKey(date) ?? false;
        var zone = TimeZones.Get(zoneName);

        DateTimeOffset At(double seconds) =>
            TimeZoneInfo.ConvertTime(DateTimeOffset.UnixEpoch.AddSeconds(seconds), zone);

        // Time added by hand is more activity, from the user rather than
        // a computer: its pieces join the measured blocks, and a gap
        // beside one is bridged as any other gap is.  With no added time
        // the blocks are the measured ones, and so is the work.
        var measured = Blocks(timestamps, limitAt);
        var declared = AddedTime.Spans(
            measured, edges?.First ?? timestamps[0], edges?.Last ?? timestamps[^1], added.On(date));
        var blocks = Combine(measured, declared, seconds => limitAt(At(seconds)));
        var custom = own || declared.Count > 0;

        // A day marked whole keeps its row and its range, and counts
        // nothing, the added time included.
        if (marks.IsMarked(date))
        {
            return new CountedDay(date, zoneName, At(blocks[0].Start), At(blocks[^1].End), TimeSpan.Zero, custom, true);
        }

        // The work is what is left of the blocks once the marked ranges
        // are cut out, the added time with the rest.  The range runs over
        // what is left too, as the web's row prints it; a day with
        // nothing left keeps its whole range rather than lose its times.
        var left = Unmarked(blocks, marks.RangesOn(date), seconds => At(seconds).TimeOfDay.TotalSeconds);
        var work = TimeSpan.FromSeconds(left.Sum(block => block.End - block.Start));
        var from = left.Count > 0 ? left[0].Start : blocks[0].Start;
        var to = left.Count > 0 ? left[^1].End : blocks[^1].End;

        return new CountedDay(date, zoneName, At(from), At(to), work, custom, false);
    }

    /// <summary>
    /// The measured blocks and the added pieces as one day: their union,
    /// with every gap left bridged where it is no longer than the limit
    /// in force where it begins, as the measurements were.  A gap
    /// between two measured blocks was too long before and stays so.
    /// </summary>
    private static List<(double Start, double End)> Combine(
        List<(double Start, double End)> measured,
        List<(double Start, double End)> declared,
        Func<double, TimeSpan> limitAt)
    {
        if (declared.Count == 0)
        {
            return measured;
        }

        var combined = new List<(double Start, double End)>();

        foreach (var block in measured.Concat(declared).OrderBy(block => block.Start).ThenBy(block => block.End))
        {
            // Overlapping pieces have a gap below zero, within any limit.
            if (combined.Count > 0 && block.Start - combined[^1].End <= limitAt(combined[^1].End).TotalSeconds)
            {
                combined[^1] = (combined[^1].Start, Math.Max(combined[^1].End, block.End));
            }
            else
            {
                combined.Add(block);
            }
        }

        return combined;
    }

    private static double Seconds(DateTimeOffset timestamp) => (timestamp - DateTimeOffset.UnixEpoch).TotalSeconds;

    /// <summary>
    /// The blocks with the marked ranges cut out, as the web's
    /// <c>unmarked</c> leaves them.  A block is placed at its start's
    /// time of day plus its length, as the web places it, so a block
    /// that begins after midnight is on the date's early hours; a block
    /// of one sample is marked whole or not at all.
    /// </summary>
    private static List<(double Start, double End)> Unmarked(
        List<(double Start, double End)> blocks,
        IReadOnlyList<MarkRange> ranges,
        Func<double, double> ofDay)
    {
        if (ranges.Count == 0)
        {
            return blocks;
        }

        // The web's markedSpans: each block's overlap with each range,
        // as instants, and a block of one sample inside a range as a
        // span of no length.
        var spans = new List<(double Start, double End)>();

        foreach (var block in blocks)
        {
            var start = ofDay(block.Start);
            var end = start + block.End - block.Start;

            if (end == start)
            {
                if (ranges.Any(range => range.From <= start && start < range.To))
                {
                    spans.Add((block.Start, block.Start));
                }

                continue;
            }

            // A block that runs across midnight ends past 24 hours; its
            // part after midnight is on the date's early hours too, as a
            // block that began there would be, so the ranges are tried
            // there a day later as well.
            for (var shift = 0.0; shift < end; shift += 86_400)
            {
                foreach (var range in ranges)
                {
                    var from = Math.Max(start, range.From + shift);
                    var to = Math.Min(end, range.To + shift);

                    if (to > from)
                    {
                        spans.Add((block.Start + from - start, block.Start + to - start));
                    }
                }
            }
        }

        if (spans.Count == 0)
        {
            return blocks;
        }

        spans.Sort();

        // The web's splitMarked, keeping only the pieces not marked.
        var pieces = new List<(double Start, double End)>();

        foreach (var block in blocks)
        {
            if (block.End == block.Start)
            {
                var marked = spans.Any(span =>
                    span.Start == block.Start || (span.Start < block.Start && block.Start < span.End));

                if (!marked)
                {
                    pieces.Add(block);
                }

                continue;
            }

            var at = block.Start;
            var cut = false;

            foreach (var span in spans)
            {
                if (span.End <= at || span.Start >= block.End)
                {
                    continue;
                }

                if (span.Start > at)
                {
                    pieces.Add((at, span.Start));
                }

                cut = true;
                at = Math.Min(block.End, span.End);
            }

            if (at < block.End || !cut)
            {
                pieces.Add((at, block.End));
            }
        }

        return pieces;
    }
}
