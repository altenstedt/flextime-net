using System.Text;

namespace Flextime;

/// <summary>
/// Text from the server, the network or an exception, made safe to print.
/// Spectre's markup escaping and Console.WriteLine both pass control
/// characters through, and a terminal acts on them: an escape sequence in
/// a computer name could recolour, retitle or rewrite the screen.
/// </summary>
public static class TerminalText
{
    /// <summary>
    /// Drops C0 and C1 control characters except newline and tab, DEL,
    /// the bidi overrides, isolates and marks that can make text read in
    /// an order other than the one it is in, the line and paragraph
    /// separators some terminals break on, and the invisible zero-width
    /// space and byte order mark.  The zero-width joiners stay: emoji and
    /// some scripts need them.  Null reads as empty.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!text.Any(IsUnsafe))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);

        foreach (var character in text)
        {
            if (!IsUnsafe(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static bool IsUnsafe(char character) => character switch
    {
        '\n' or '\t' => false,
        < ' ' => true,
        >= '\u007f' and <= '\u009f' => true,
        '\u061c' => true,
        '\u200b' or '\u200e' or '\u200f' => true,
        '\u2028' or '\u2029' => true,
        >= '\u202a' and <= '\u202e' => true,
        >= '\u2066' and <= '\u2069' => true,
        '\ufeff' => true,
        _ => false,
    };
}
