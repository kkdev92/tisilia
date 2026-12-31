using System.Globalization;
using System.Text;

namespace Tisilia.Tool;

/// <summary>
/// Text for a terminal or a CI log that quotes a document. A contract can come from another team or from a pull request, and only
/// some of its strings are held to a pattern: a property name, a media type or a format can contain any character.
/// </summary>
internal static class ConsoleText
{
    /// <summary>
    /// <paramref name="text"/> as one line that shows what it contains. A line break (it would begin a line of its own, where a CI
    /// service reads its commands), an escape sequence (a terminal carries it out), a direction control (the text would be shown in
    /// another order than it has) and the mark of a CI command are written the way a JSON string escapes them.
    /// </summary>
    public static string Line(string text)
    {
        StringBuilder? line = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!IsActedOn(c) && !MarksCommand(text, i))
            {
                line?.Append(c);
                continue;
            }

            line ??= new StringBuilder(text.Length + 16).Append(text, 0, i);
            line.Append(c switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
            });
        }

        return line?.ToString() ?? text;
    }

    // "##vso[...]" (Azure Pipelines) and "##[...]" (the older form of GitHub Actions) are commands wherever a line has them, and
    // "::...::" (GitHub Actions) is one at the start of a line or after spaces there
    private static bool MarksCommand(string text, int i) => text[i] switch
    {
        '#' => i > 0 && text[i - 1] == '#',
        ':' => i + 1 < text.Length && text[i + 1] == ':' && text.AsSpan(0, i).IsWhiteSpace(),
        _ => false,
    };

    // the control characters; Unicode's two line separators and the direction controls next to them; the other direction controls
    private static bool IsActedOn(char c)
        => char.IsControl(c) || (int)c is (>= 0x2028 and <= 0x202E) or (>= 0x2066 and <= 0x2069) or 0x061C or 0x200E or 0x200F;
}
