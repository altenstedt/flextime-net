using System.Globalization;
using System.Text;

namespace Flextime.Daemon;

/// <summary>
/// Small files that only save work.  Whatever is wrong with one —
/// missing, empty, cut short, garbage, too large, a link, a directory, a
/// pipe, unreadable — reads as nothing, and the caller does the work it
/// would have saved.  A write goes through a whole-file replace, and a
/// write that fails is let go: the work is done again next time.
/// </summary>
public static class CacheFile
{
    /// <summary>Every cache file is a few lines; anything larger is not one this version wrote.</summary>
    public const int MaxBytes = 4096;

    /// <summary>
    /// The lines of <paramref name="path"/> when its first line is
    /// <paramref name="version"/>, without that line; null otherwise.
    /// </summary>
    public static string[]? TryRead(string path, string version)
    {
        try
        {
            var info = new FileInfo(path);

            // As the pending marks: a link, a directory, an empty "file"
            // (which may be a pipe, and would block the open) and a large
            // one are never opened.
            if (info.LinkTarget != null || !info.Exists || info.Length == 0 || info.Length > MaxBytes)
            {
                return null;
            }

            string text;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
            {
                var buffer = new char[MaxBytes + 1];
                var length = reader.ReadBlock(buffer, 0, buffer.Length);

                if (length > MaxBytes)
                {
                    return null;
                }

                text = new string(buffer, 0, length);
            }

            // Written whole with a final line break, so a file without one
            // was not written by this.
            if (!text.EndsWith('\n'))
            {
                return null;
            }

            var lines = text[..^1].Split('\n');

            return lines[0] == version ? lines[1..] : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                               or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="version"/>
    /// and <paramref name="lines"/>.  False when it could not; a line
    /// with a line break in it is never written.
    /// </summary>
    public static bool TryWrite(string path, string version, params string[] lines)
    {
        if (lines.Any(line => line.Contains('\n') || line.Contains('\r')))
        {
            return false;
        }

        try
        {
            var directory = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(directory))
            {
                PrivateFolder.Ensure(directory);
            }

            var bytes = Encoding.UTF8.GetBytes(string.Concat(new[] { version }.Concat(lines).Select(line => line + "\n")));

            PrivateFile.Replace(path, stream => stream.Write(bytes));

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A UTC date as written in a cache file.</summary>
    public static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool TryParse(string text, out DateOnly date) =>
        FixedDates.TryReadDate(text, out date)
        || DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

/// <summary>
/// The hostname sync last reported, and the UTC day it did.  The server
/// moves the day a hostname was last seen at most once a day, so asking
/// more often only costs requests; and a scheduled sync is a new process
/// every time, so this has to outlive the process.  Only a report the
/// server took is recorded.  A file that is wrong in any way means the
/// report is sent again: at worst one request more.
/// </summary>
public static class HostnameReport
{
    private const string Version = "flextime hostname 1";

    /// <summary>Whether <paramref name="path"/> says this hostname was reported on this UTC day.</summary>
    public static bool Reported(string path, string hostname, DateOnly today) =>
        CacheFile.TryRead(path, Version) is [var day, var name]
        && CacheFile.TryParse(day, out var date)
        // Another day, earlier or later, is no answer for today: a clock
        // that was ahead must not keep the report back.
        && date == today
        && name == hostname;

    public static bool Write(string path, string hostname, DateOnly today) =>
        CacheFile.TryWrite(path, Version, CacheFile.Format(today), hostname);
}
