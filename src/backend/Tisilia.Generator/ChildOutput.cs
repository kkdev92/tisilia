using System.Text;
using System.Text.Unicode;

namespace Tisilia.Generator;

/// <summary>
/// What a child process writes to a pipe, as text. The .NET CLI writes UTF-8 whatever the console's code page is, and so
/// does Node.js; an application started without the CLI, and cmd.exe, write in the console's code page. On Windows .NET
/// reads a child's output in the console's code page unless it is told otherwise, which garbles the UTF-8 and loses some of
/// its bytes for good. Here a line is UTF-8 where its bytes are UTF-8, and in the console's code page elsewhere.
/// </summary>
public static class ChildOutput
{
    /// <summary>
    /// The console's code page as this process found it, for the lines that are not UTF-8. It is read once, when this class
    /// is first used: a program that sets <see cref="Console.OutputEncoding"/> reads this property before it does.
    /// </summary>
    public static Encoding ConsoleEncoding { get; } = Console.OutputEncoding;

    /// <summary>
    /// The encoding to read a child's output with (<c>StandardOutputEncoding</c>, <c>StandardErrorEncoding</c>): each byte
    /// becomes one char, and <see cref="Text(string)"/> turns what was read into the text.
    /// </summary>
    public static Encoding Bytes => Encoding.Latin1;

    /// <summary>The text of what was read with <see cref="Bytes"/>, line by line; the line ends stay as they are.</summary>
    public static string Text(string read) => Text(read, ConsoleEncoding);

    /// <summary>As <see cref="Text(string)"/>, with the encoding of the lines that are not UTF-8.</summary>
    public static string Text(string read, Encoding elsewhere)
    {
        if (Ascii.IsValid(read))
        {
            return read;
        }

        var text = new StringBuilder(read.Length);
        for (var start = 0; start < read.Length;)
        {
            var end = read.IndexOf('\n', start) is var feed and >= 0 ? feed + 1 : read.Length;
            var line = Encoding.Latin1.GetBytes(read, start, end - start);
            text.Append(Utf8.IsValid(line) ? Encoding.UTF8.GetString(line) : elsewhere.GetString(line));
            start = end;
        }

        return text.ToString();
    }
}
