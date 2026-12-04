using System.Globalization;
using Flextime;
using Flextime.Daemon;

namespace Test.Flextime;

// The readers of the fixed forms that stand in for the general parser:
// whatever they read, the parser reads the same.
public class FixedDatesTests
{
    public static TheoryData<string> Starts => new()
    {
        "2026-12-04T091500",
        "0001-01-01T000000",
        "9999-12-31T235959",
        "2024-02-29T120000",
        "2000-02-29T120000",
        "2100-02-29T120000",
        "2026-02-29T120000",
        "2026-04-31T000000",
        "2026-00-10T000000",
        "2026-13-10T000000",
        "2026-12-00T000000",
        "2026-12-32T000000",
        "0000-01-01T000000",
        "2026-12-04T240000",
        "2026-12-04T236000",
        "2026-12-04T235960",
        "2026-12-04t091500",
        "2026-12-04 091500",
        "2026/12/04T091500",
        "2026-12-04T09150",
        "2026-12-04T0915000",
        " 2026-12-04T09150",
        "2026-12-04T09150 ",
        "2026-12-04T09:150",
        "2026-12-0٤T091500",
        "+026-12-04T091500",
        "-026-12-04T091500",
        "",
    };

    [Theory]
    [MemberData(nameof(Starts))]
    public void A_start_reads_as_the_parser_reads_it(string text)
    {
        var parsed = DateTime.TryParseExact(text, "yyyy-MM-ddTHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var expected);

        if (FixedDates.TryReadStart(text, out var started))
        {
            // Whatever the reader takes, the parser takes the same.
            Assert.True(parsed);
            Assert.Equal(expected, started);
            Assert.Equal(expected.Kind, started.Kind);
        }
        else
        {
            // Left to the parser, which may still take it.
            Assert.Equal(default, started);
        }
    }

    [Fact]
    public void Every_second_of_a_leap_year_and_more_reads_as_the_parser_reads_it()
    {
        var time = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Every day of a leap year at a few times, and a year of hours.
        for (var i = 0; i < 366 * 24; i++, time = time.AddHours(1).AddSeconds(7))
        {
            var text = time.ToString("yyyy-MM-ddTHHmmss", CultureInfo.InvariantCulture);

            Assert.True(FixedDates.TryReadStart(text, out var started));
            Assert.Equal(time, started);
        }
    }

    public static TheoryData<string> Dates => new()
    {
        "2026-12-04",
        "2024-02-29",
        "2026-02-29",
        "2026-11-31",
        "0001-01-01",
        "9999-12-31",
        "0000-12-31",
        "2026-1-04",
        "2026-12-4",
        "2026-12-04 ",
        "20261204",
        "2026-12-04T",
        "",
    };

    [Theory]
    [MemberData(nameof(Dates))]
    public void A_date_reads_as_the_parser_reads_it(string text)
    {
        var parsed = DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected);

        if (FixedDates.TryReadDate(text, out var date))
        {
            Assert.True(parsed);
            Assert.Equal(expected, date);
        }

        // And through the cache file reader, which asks the parser too.
        Assert.Equal(parsed, CacheFile.TryParse(text, out var read));
        Assert.Equal(expected, read);
    }

    [Theory]
    [InlineData("2026-12-04T09:15:00.0000000+00:00")]
    [InlineData("2026-12-04T10:15:00.1234567+01:00")]
    [InlineData("2026-12-04T09:15:00.0000000Z")]
    [InlineData("2026-12-04T09:15:00+00:00")]
    [InlineData("12/04/2026 09:15:00 +00:00")]
    [InlineData("2026-12-04 09:15")]
    [InlineData("soon")]
    [InlineData("")]
    public void A_time_reads_as_the_parser_reads_it(string text)
    {
        var parsed = DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expected);

        Assert.Equal(parsed, RoundTrip.TryParse(text, out var value));
        Assert.Equal(expected, value);
        Assert.Equal(expected.Offset, value.Offset);
    }

    [Fact]
    public void A_time_written_round_trip_reads_back()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(RoundTrip.TryParse(now.ToString("O"), out var value));
        Assert.Equal(now, value);
        Assert.Equal(now.Offset, value.Offset);
    }
}
