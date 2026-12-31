using System.Globalization;
using System.Text.Json;
using Tisilia.Tool;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>What the CLI writes in place of the characters that a terminal or a CI log acts on.</summary>
public sealed class ConsoleTextTests
{
    // UAX #9: the characters that set or isolate the reading direction (Bidi_Control)
    private static readonly int[] DirectionControls = [0x061C, 0x200E, 0x200F, 0x202A, 0x202B, 0x202C, 0x202D, 0x202E, 0x2066, 0x2067, 0x2068, 0x2069];

    [Fact]
    public void Every_control_character_is_written_as_its_JSON_escape_and_every_other_one_as_itself()
    {
        for (var code = 0; code <= char.MaxValue; code++)
        {
            var c = (char)code;
            var line = ConsoleText.Line($"a{c}b");
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) && !DirectionControls.Contains(code))
            {
                Assert.Equal($"a{c}b", line);
                continue;
            }

            Assert.True(line.All(char.IsAscii) && !line.Any(char.IsControl), $"U+{code:X4} is written as '{line}'");
            Assert.Equal($"a{c}b", JsonSerializer.Deserialize<string>($"\"{line}\""));
        }
    }

    [Theory]
    // read anywhere in a line, by Azure Pipelines and in the older form of GitHub Actions
    [InlineData("  ##vso[task.setvariable variable=x]y", "  #*0023vso[task.setvariable variable=x]y")]
    [InlineData("media type ##[set-output name=x]y, was text/plain", "media type #*0023[set-output name=x]y, was text/plain")]
    [InlineData("###[error]x", "#*0023*0023[error]x")]
    // read at the start of a line, and after spaces there
    [InlineData("::add-mask::x", "*003a:add-mask::x")]
    [InlineData("    ::add-mask::x", "    *003a:add-mask::x")]
    public void The_marks_of_a_CI_command_are_broken_up(string text, string expected)
        => Assert.Equal(expected.Replace("*", $"{(char)92}u", StringComparison.Ordinal), ConsoleText.Line(text));

    [Theory]
    [InlineData("a C# type, # 1")]
    [InlineData("Shop::Order: ::1")]
    [InlineData(": a colon")]
    public void A_single_mark_and_one_inside_a_line_stay(string text) => Assert.Same(text, ConsoleText.Line(text));

    [Fact]
    public void Text_without_them_is_the_same_string()
    {
        var text = $"C:{(char)92}new{(char)92}tisilia.contract.json: \"注文\" {char.ConvertFromUtf32(0x1F600)} …";
        Assert.Same(text, ConsoleText.Line(text));
        Assert.Equal("", ConsoleText.Line(""));
    }
}
