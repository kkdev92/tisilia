namespace Tisilia.Tool;

public static partial class Commands
{
    /// <summary>How often <c>watch</c> looks at the few files it follows.</summary>
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// <c>watch --config file [--evidence …] [--trusted-issuer …] [--runs n] [--debounce-ms n]</c>: regenerate the client whenever the
    /// contract, the config or an evidence file changes. Exactly the <c>generate</c> pipeline runs: no export, no
    /// npm, no module execution — those stay separate commands. <c>--runs</c> stops after that many generations (CI / tests).
    /// </summary>
    public static async Task<int> WatchAsync(CommandLine cli, bool json)
    {
        cli.Accept("watch", "config", "evidence", "trusted-issuer", "force", "runs", "debounce-ms");
        var configPath = Path.GetFullPath(cli.Require("config"));
        var maxRuns = cli.WholeNumber("runs", int.MaxValue);
        var debounce = TimeSpan.FromMilliseconds(cli.WholeNumber("debounce-ms", 300));
        if (maxRuns < 1)
        {
            throw new UsageException("--runs must be at least 1");
        }

        var evidence = EvidencePaths(cli);
        var trusted = TrustedIssuers(cli);
        var runs = 0;
        var inputs = new WatchedInputs();
        var last = Generate(configPath, evidence, trusted, cli.Flag("force"), json, inputs.Add);
        runs++;
        if (runs >= maxRuns)
        {
            return last;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.Error.WriteLine($"tisilia watch: watching {inputs.Count} file(s) for changes; `generate` reruns on change (export and npm are never run here). Ctrl+C stops.");
        while (runs < maxRuns)
        {
            try
            {
                while (!inputs.Changed())
                {
                    await Task.Delay(WatchInterval, cts.Token).ConfigureAwait(false);
                }

                await Task.Delay(debounce, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            Console.Error.WriteLine($"tisilia watch: change detected, run {runs + 1}");
            var before = inputs;
            inputs = new WatchedInputs();
            try
            {
                last = Generate(configPath, evidence, trusted, cli.Flag("force"), json, inputs.Add);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a file still being written by another program (an editor saving, an export replacing the contract): this run
                // fails, watching goes on, and the next change runs again
                Console.Error.WriteLine($"tisilia watch: run {runs + 1} failed: {e.Message}");
                last = ExitCodes.ConfigOrSchema;
            }

            runs++;
            // the run names its inputs: after a config that could not be read is repaired, or one that now names another
            // contract, they are other files
            if (runs < maxRuns && !inputs.SameFilesAs(before))
            {
                Console.Error.WriteLine($"tisilia watch: now watching {inputs.Count} file(s)");
            }
        }

        return last;
    }
}
