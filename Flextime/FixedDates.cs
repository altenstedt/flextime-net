namespace Flextime;

/// <summary>
/// Dates and times in the fixed forms Flextime writes them in, read digit
/// by digit.  The general parser reads them the same, but it is slow for
/// thousands of file names, and on first use it loads the culture's
/// collation data, which a scheduled sync with nothing new otherwise
/// never needs.  Each reader is false for anything not exactly in its
/// form or not a real date, and the caller then asks the parser, so
/// nothing reads differently.
/// </summary>
public static class FixedDates
{
    /// <summary>yyyy-MM-dd.</summary>
    public static bool TryReadDate(ReadOnlySpan<char> text, out DateOnly date)
    {
        date = default;

        if (text.Length != 10 || !TryDate(text, out var year, out var month, out var day))
        {
            return false;
        }

        date = new DateOnly(year, month, day);

        return true;
    }

    /// <summary>yyyy-MM-ddTHHmmss, as UTC: the name listen gives a file.</summary>
    public static bool TryReadStart(ReadOnlySpan<char> text, out DateTime started)
    {
        started = default;

        if (text.Length != 17 || text[10] != 'T'
            || !TryDate(text, out var year, out var month, out var day)
            || !TryDigits(text[11..13], out var hour) || !TryDigits(text[13..15], out var minute)
            || !TryDigits(text[15..17], out var second)
            || hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        started = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);

        return true;
    }

    // The yyyy-MM-dd at the start of text.
    private static bool TryDate(ReadOnlySpan<char> text, out int year, out int month, out int day)
    {
        month = day = 0;

        return TryDigits(text[..4], out year) && text[4] == '-'
            && TryDigits(text[5..7], out month) && text[7] == '-'
            && TryDigits(text[8..10], out day)
            && year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    private static bool TryDigits(ReadOnlySpan<char> text, out int value)
    {
        value = 0;

        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }

            value = value * 10 + (c - '0');
        }

        return true;
    }
}
