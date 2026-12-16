using System.Text.Json;
using Flextime;
using Flextime.Daemon;

namespace Test.Flextime;

// The shared scenarios of altenstedt/flextime#29, which the web's suite
// runs too: time added by hand counts as measured time.  Samples once a
// minute, zone UTC, idle limit ten minutes unless stated.
public class DayCountTests
{
    private const string Utc = "UTC";

    // Tuesday 2026-12-15.
    private static readonly DateOnly Date = new(2026, 12, 15);

    private static DateTimeOffset At(DateOnly date, int hour, int minute = 0) =>
        new(date.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);

    // A sample a minute, from and to the instants given, inclusive.
    private static IEnumerable<DateTimeOffset> Minutes(DateTimeOffset from, DateTimeOffset to) =>
        Enumerable.Range(0, (int)(to - from).TotalMinutes + 1).Select(minute => from.AddMinutes(minute));

    private static IEnumerable<DateTimeOffset> Minutes((int Hour, int Minute) from, (int Hour, int Minute) to) =>
        Minutes(At(Date, from.Hour, from.Minute), At(Date, to.Hour, to.Minute));

    // S1's samples: 08:00 to 11:37, and 13:12 to 17:00.
    private static readonly DateTimeOffset[] Lunch = [.. Minutes((8, 0), (11, 37)), .. Minutes((13, 12), (17, 0))];

    // S1's added range, 12:12 to 13:12: a meeting after lunch.
    private static readonly AddedTime Meeting = Added(new AddedDay(null, null, [new MarkRange(12 * 3600 + 720, 13 * 3600 + 720)]));

    private static AddedTime Added(AddedDay day) => new(new Dictionary<DateOnly, AddedDay> { [Date] = day });

    private static Marks Marked(params MarkRange[] ranges) =>
        new(new HashSet<DateOnly>(), new Dictionary<DateOnly, IReadOnlyList<MarkRange>> { [Date] = ranges });

    private static CountedDay Day(
        IReadOnlyList<DateTimeOffset> timestamps,
        AddedTime? added = null,
        Marks? marks = null,
        int limit = 10,
        IdlePolicy? policy = null) =>
        DayCount.Day(Utc, timestamps, policy, limit, marks ?? Marks.Empty, added ?? AddedTime.Empty)!;

    private static string Time(DateTimeOffset value) => value.ToString("HH:mm");

    [Fact]
    public void S1_added_time_after_lunch_leaves_the_lunch_gap_as_it_was()
    {
        var day = Day(Lunch, Meeting);

        // The 35 minutes from 11:37 to 12:12 stay out at ten minutes.
        Assert.Equal(new TimeSpan(8, 25, 0), day.Work);
        Assert.Equal("08:00", Time(day.Start));
        Assert.Equal("17:00", Time(day.End));
        Assert.True(day.Custom);
    }

    [Fact]
    public void S2_a_gap_beside_added_time_is_bridged_by_the_limit() =>
        // At forty minutes the 35 minutes before the meeting are bridged;
        // the 95 measured minutes from 11:37 to 13:12 were not.
        Assert.Equal(TimeSpan.FromHours(9), Day(Lunch, Meeting, limit: 40).Work);

    [Fact]
    public void S3_a_mark_takes_out_added_time() =>
        Assert.Equal(new TimeSpan(7, 55, 0), Day(Lunch, Meeting, Marked(new MarkRange(12 * 3600 + 1800, 13 * 3600))).Work);

    [Fact]
    public void S4_started_runs_to_the_first_sample_even_when_it_is_marked()
    {
        var day = Day(
            [.. Minutes((8, 0), (12, 0))],
            Added(new AddedDay(7 * 3600, null, [])),
            Marked(new MarkRange(8 * 3600, 9 * 3600)));

        // 07:00 to 08:00 added, 08:00 to 09:00 marked, 09:00 to 12:00.
        Assert.Equal(TimeSpan.FromHours(4), day.Work);
        Assert.Equal("07:00", Time(day.Start));
        Assert.Equal("12:00", Time(day.End));
    }

    [Fact]
    public void S5_a_day_marked_whole_counts_nothing()
    {
        var day = Day(Lunch, Meeting, new Marks(new HashSet<DateOnly> { Date }));

        Assert.Equal(TimeSpan.Zero, day.Work);
        Assert.True(day.NotWork);

        // It still has its added time, so it still has its dot.
        Assert.True(day.Custom);
    }

    // S6: computer A from 08:00 to 12:00, B from 13:00 to 17:00, and
    // Started at 07:00.
    private static readonly long[] ComputerA = [.. Minutes((8, 0), (12, 0)).Select(item => item.ToUnixTimeSeconds())];
    private static readonly long[] ComputerB = [.. Minutes((13, 0), (17, 0)).Select(item => item.ToUnixTimeSeconds())];

    private static DeltaZoneDataContract Item(IEnumerable<long> timestamps)
    {
        var sorted = timestamps.Order().ToArray();

        return new DeltaZoneDataContract(Utc, sorted.Select((item, i) => i == 0 ? item : item - sorted[i - 1]).ToArray());
    }

    [Fact]
    public void S6_both_computers_count_started_to_the_first_activity()
    {
        var days = PrintData.Count(
            [Item([.. ComputerA, .. ComputerB])], null, Marks.Empty, Added(new AddedDay(7 * 3600, null, [])), Date, Date);

        Assert.Equal(TimeSpan.FromHours(9), Assert.Single(days).Work);
    }

    [Fact]
    public void S6_one_computer_counts_started_to_the_first_activity_on_any()
    {
        var added = Added(new AddedDay(7 * 3600, null, []));
        var edges = PrintData.Edges([Item([.. ComputerA, .. ComputerB])]);

        var day = Assert.Single(PrintData.Count([Item(ComputerB)], null, Marks.Empty, added, Date, Date, edges));

        // 07:00 to 08:00 added, then B's four hours; not 07:00 to 13:00.
        Assert.Equal(TimeSpan.FromHours(5), day.Work);
        Assert.Equal("07:00", Time(day.Start));
        Assert.Equal("17:00", Time(day.End));
    }

    [Fact]
    public void S7_a_block_across_midnight_is_not_marked_on_the_early_hours()
    {
        // 20:00 to 00:40 in one block, placed from 20:00 on past 24 hours,
        // as the web places it: 00:00 to 01:00 marked takes nothing.
        var timestamps = Minutes(At(Date, 20), At(Date.AddDays(1), 0, 40)).ToArray();

        var marked = Day(timestamps, marks: Marked(new MarkRange(0, 3600)));

        Assert.Equal(new TimeSpan(4, 40, 0), Day(timestamps).Work);
        Assert.Equal(new TimeSpan(4, 40, 0), marked.Work);
    }

    [Fact]
    public void S7_a_block_after_midnight_is_marked_on_the_early_hours()
    {
        // 20:00 to 23:30, then a block of its own from 00:10 to 00:40:
        // it begins on the date's early hours, so 00:10 to 00:40 marked
        // takes it out, as in the web.
        DateTimeOffset[] timestamps =
        [
            .. Minutes(At(Date, 20), At(Date, 23, 30)),
            .. Minutes(At(Date.AddDays(1), 0, 10), At(Date.AddDays(1), 0, 40)),
        ];

        var whole = Day(timestamps);
        var marked = Day(timestamps, marks: Marked(new MarkRange(600, 2400)));

        Assert.Equal(TimeSpan.FromMinutes(30), whole.Work - marked.Work);
        Assert.Equal(At(Date, 23, 30), marked.End);
    }

    [Fact]
    public void S8_a_day_with_nothing_added_or_marked_counts_as_before()
    {
        // A curve of five minutes until 08:00, thirty until 17:00 and
        // fifteen after, and samples at uneven gaps of up to an hour.
        var curve = IdleProfile.Decode(JsonDocument.Parse("[[480, 5], [540, 30], [420, 15]]").RootElement);
        var policy = new IdlePolicy(curve, [], [], new Dictionary<DateOnly, IdleProfile>());
        var random = new Random(29);

        for (var run = 0; run < 50; run++)
        {
            var at = At(Date, 6).AddSeconds(random.Next(0, 3600));
            var timestamps = new List<DateTimeOffset>();

            while (at < At(Date, 22))
            {
                timestamps.Add(at);
                at = at.AddSeconds(random.Next(0, 10) == 0 ? random.Next(60, 3600) : random.Next(30, 120));
            }

            // The count before added time joined the blocks: every gap
            // no longer than the limit where it begins.
            var expected = TimeSpan.Zero;

            for (var i = 1; i < timestamps.Count; i++)
            {
                var gap = timestamps[i] - timestamps[i - 1];

                if (gap <= curve.LimitAt(timestamps[i - 1].TimeOfDay))
                {
                    expected += gap;
                }
            }

            var day = Day(timestamps, policy: policy);

            Assert.Equal(expected, day.Work);
            Assert.Equal(timestamps[0], day.Start);
            Assert.Equal(timestamps[^1], day.End);
            Assert.False(day.Custom);
        }
    }
}
