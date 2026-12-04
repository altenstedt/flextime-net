using System.Globalization;

namespace Flextime.Daemon;

/// <summary>
/// Reads back a time written with the "O" format, as the token and state
/// files hold them.  The general parser reads those the same, but on
/// first use it loads the culture's collation data, which is most of
/// what reading the token costs every command; the exact "O" reader
/// needs none of it.  Anything else still goes to the general parser.
/// </summary>
public static class RoundTrip
{
    public static bool TryParse(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value)
        || DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
}
