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
    [InlineData("force")]
    [InlineData("allow-execute-project")]
    public void A_flag_does_not_take_the_argument_after_it_as_its_value(string flag)
    {
        // "--no-build ./Api" must not read "./Api" as the value of --no-build: the flag would then count as not given
        var cli = new CommandLine(["export", "--" + flag, "./Api"]);
        Assert.True(cli.Flag(flag));
        Assert.Equal(["export", "./Api"], cli.Positional);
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
