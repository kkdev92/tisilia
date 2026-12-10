using System.Text;
using Tisilia.Generator;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>What a child process wrote is UTF-8 where a line is UTF-8 and in the console's code page elsewhere.</summary>
public class ChildOutputTests
{
    /// <summary>The code page of a console on a Japanese Windows.</summary>
    private static readonly Encoding ShiftJis = CodePagesEncodingProvider.Instance.GetEncoding(932)!;

    /// <summary>What a child's pipe gives when it is read with <see cref="ChildOutput.Bytes"/>.</summary>
    private static string Read(Encoding writtenIn, string text) => ChildOutput.Bytes.GetString(writtenIn.GetBytes(text));

    [Fact]
    public void Every_byte_is_read_as_one_char()
    {
        var bytes = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        Assert.Equal(string.Concat(bytes.Select(value => (char)value)), ChildOutput.Bytes.GetString(bytes));
    }

    [Theory]
    [InlineData("error CS1003: 構文エラーです。',' が必要です")]
    [InlineData(@"C:\設定\app.proj(1,79): error : ø")]
    [InlineData("😀 → é")]
    public void A_line_of_UTF8_is_UTF8_whatever_the_code_page_is(string line)
    {
        Assert.Equal(line, ChildOutput.Text(Read(Encoding.UTF8, line), ShiftJis));
        Assert.Equal(line, ChildOutput.Text(Read(Encoding.UTF8, line), Encoding.Latin1));
    }

    [Fact]
    public void A_line_that_is_not_UTF8_is_in_the_code_page()
    {
        const string line = "アクセスが拒否されました。";
        Assert.Equal(line, ChildOutput.Text(Read(ShiftJis, line), ShiftJis));
    }

    [Fact]
    public void Lines_are_told_apart_one_by_one_and_keep_their_ends()
    {
        // a line of the .NET CLI, one an application wrote in the console's code page, ASCII, and a last line without an end
        var read = Read(Encoding.UTF8, "ビルドに失敗しました。\r\n") + Read(ShiftJis, "設定ファイルを読み込めません\n") + "exit 1\r\n" + Read(Encoding.UTF8, "é");
        Assert.Equal("ビルドに失敗しました。\r\n設定ファイルを読み込めません\nexit 1\r\né", ChildOutput.Text(read, ShiftJis));
    }

    [Fact]
    public void ASCII_is_what_was_read()
    {
        const string read = "Build succeeded.\r\n    0 Warning(s)\r\n";
        Assert.Same(read, ChildOutput.Text(read, ShiftJis));
        Assert.Equal("", ChildOutput.Text("", ShiftJis));
    }

    [Fact]
    public void A_line_that_is_neither_is_read_without_failing()
    {
        // 0xFF is no UTF-8, and the code page here is UTF-8 as well: the byte becomes the replacement character
        Assert.Equal((char)0xFFFD + "A", ChildOutput.Text(ChildOutput.Bytes.GetString([0xFF, 0x41]), Encoding.UTF8));
    }
}
