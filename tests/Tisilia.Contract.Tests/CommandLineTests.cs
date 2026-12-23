using Tisilia.Tool;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>The argument parser: what a command line carries, and which of it a command takes.</summary>
public sealed class CommandLineTests
{
    [Fact]
    public void A_command_takes_the_options_it_declares_and_format()
    {
        var cli = new CommandLine(["generate", "--config", "tisilia.json", "--force", "--format", "json"]).Accept("generate", "config", "evidence", "force");
        Assert.Equal(("tisilia.json", true, null, "json"), (cli.Option("config"), cli.Flag("force"), cli.Option("evidence"), cli.Option("format")));
    }

    [Theory]
    // a typo of one of the command's options is named with the option it resembles
    [InlineData("--evidnce", "'generate' does not take --evidnce (did you mean --evidence?); its options are --config --evidence --force --format")]
    [InlineData("--Force", "'generate' does not take --Force (did you mean --force?); its options are --config --evidence --force --format")]
    // an option of another command, and one of none, are named alone
    [InlineData("--project", "'generate' does not take --project; its options are --config --evidence --force --format")]
    [InlineData("--x", "'generate' does not take --x; its options are --config --evidence --force --format")]
    public void An_option_the_command_does_not_declare_is_refused_by_name(string option, string message)
    {
        var cli = new CommandLine(["generate", "--config", "tisilia.json", option, "value"]);
        Assert.Equal(message, Assert.Throws<UsageException>(() => cli.Accept("generate", "config", "evidence", "force")).Message);
    }

    [Fact]
    public void Every_unknown_option_is_named_at_once()
    {
        var cli = new CommandLine(["diff", "--old", "a.json", "--nwe", "b.json", "--verbose", "--strict=true"]);
        Assert.Equal("'diff' does not take --nwe (did you mean --new?), --strict, --verbose; its options are --format --new --old",
            Assert.Throws<UsageException>(() => cli.Accept("diff", "old", "new")).Message);
    }

    [Theory]
    [InlineData("no-build")]
    [InlineData("check")]
    [InlineData("force")]
    [InlineData("allow-execute-project")]
    public void A_flag_does_not_take_the_argument_after_it_as_its_value(string flag)
    {
        // "--no-build ./Api" must not read "./Api" as the value of --no-build: the flag would then count as not given
        var cli = new CommandLine(["export", "--" + flag, "./Api"]);
        Assert.True(cli.Flag(flag));
        Assert.Equal(["export", "./Api"], cli.Positional);
    }

    [Theory]
    // a list written with spaces: the command would run with its first value only
    [InlineData("'generate' does not take 'b.json'; write the values of --evidence as one list, with commas and without spaces", "--evidence", "a.json", "b.json")]
    [InlineData("'generate' does not take 'b.json', 'c.json'; write the values of --evidence as one list, with commas and without spaces", "--evidence", "a.json,", "b.json", "c.json", "--force")]
    [InlineData("--evidence is given more than once; write its values as one list, with commas and without spaces", "--evidence", "a.json", "--evidence", "b.json")]
    [InlineData("--config is given more than once", "--config", "other.json")]
    // the default would take the place of a missing value
    [InlineData("--evidence needs a value", "--evidence")]
    [InlineData("--evidence needs a value", "--evidence", "--force")]
    [InlineData("--evidence needs a value", "--evidence", "")]
    [InlineData("--evidence needs a value", "--evidence=")]
    [InlineData("--format needs a value", "--format")]
    // and a flag with a value nobody reads would count as not given
    [InlineData("--force takes no value, but is given 'yes'", "--force=yes")]
    [InlineData("'generate' does not take './Api'", "--force", "./Api")]
    [InlineData("'generate' does not take 'tisilia.json'", "--", "tisilia.json")]
    public void An_argument_the_command_would_not_use_is_refused(string message, params string[] args)
    {
        var cli = new CommandLine(["generate", "--config", "tisilia.json", .. args]);
        Assert.Equal(message, Assert.Throws<UsageException>(() => cli.Accept("generate", "config", "evidence", "force")).Message);
    }

    [Theory]
    [InlineData("--force", true)]
    [InlineData("--force=true", true)]
    [InlineData("--force=1", true)]
    [InlineData("--force=false", false)]
    [InlineData("--force=0", false)]
    public void A_flag_can_be_written_with_its_value(string flag, bool given)
    {
        Assert.Equal(given, new CommandLine(["generate", flag]).Accept("generate", "force").Flag("force"));
    }

    [Fact]
    public void The_words_of_a_subcommand_are_no_arguments_of_it()
    {
        var cli = new CommandLine(["codec", "generate", "--project", "p.json"]).Accept("codec generate", "project");
        Assert.Equal("p.json", cli.Option("project"));
        Assert.Equal("'codec generate' does not take 'q.json'",
            Assert.Throws<UsageException>(() => new CommandLine(["codec", "generate", "q.json"]).Accept("codec generate", "project")).Message);
    }

    [Fact]
    public void Reading_an_option_the_command_did_not_declare_is_a_defect_of_the_command()
    {
        // such a command would refuse its own option as unknown whenever it is given; its first test finds it here
        var cli = new CommandLine(["diff", "--old", "a.json"]).Accept("diff", "old", "new");
        Assert.Throws<InvalidOperationException>(() => cli.Option("config"));
        Assert.Throws<InvalidOperationException>(() => cli.Flag("force"));
    }
}
