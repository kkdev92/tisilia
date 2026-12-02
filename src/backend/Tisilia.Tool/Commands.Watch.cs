namespace Tisilia.Tool;

public static partial class Commands
{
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
        var last = Generate(configPath, evidence, trusted, cli.Flag("force"), json, out var inputs);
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
        using var signal = new SemaphoreSlim(0);
        using var observed = new WatchedInputs(signal);
        observed.Observe(inputs);
        Console.Error.WriteLine($"tisilia watch: {observed.Describe()} for changes; `generate` reruns on change (export and npm are never run here). Ctrl+C stops.");
        while (runs < maxRuns)
        {
            try
            {
                await signal.WaitAsync(cts.Token).ConfigureAwait(false);
                await Task.Delay(debounce, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            while (signal.CurrentCount > 0)
            {
                signal.Wait(0);
            }

            Console.Error.WriteLine($"tisilia watch: change detected, run {runs + 1}");
            try
            {
                last = Generate(configPath, evidence, trusted, cli.Flag("force"), json, out inputs);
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
            // contract, they are other files, possibly in directories no earlier run named
            if (runs < maxRuns && observed.Observe(inputs))
            {
                Console.Error.WriteLine($"tisilia watch: now {observed.Describe()}");
            }
        }

        return last;
    }

    /// <summary>
    /// The files a generation run depended on, and one watcher per directory that holds any of them. Each run replaces the
    /// files; watchers are added for directories that are new and dropped for directories no file is in any more.
    /// </summary>
    private sealed class WatchedInputs(SemaphoreSlim signal) : IDisposable
    {
        // paths name the same file whatever their case on Windows, and different files elsewhere
        private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly Dictionary<string, FileSystemWatcher> _watchers = new(Paths);
        private volatile HashSet<string> _files = new(Paths);
        private List<string> _unwatched = [];
        private bool _disposed;

        /// <summary>Watches <paramref name="inputs"/> instead of the files of the run before; whether that changed what is watched.</summary>
        public bool Observe(IReadOnlyList<string> inputs)
        {
            var files = new HashSet<string>(inputs.Select(Path.GetFullPath), Paths);
            var changed = !files.SetEquals(_files);
            _files = files;
            var directories = files.Select(file => Path.GetDirectoryName(file)!).ToHashSet(Paths);
            foreach (var gone in _watchers.Keys.Where(directory => !directories.Contains(directory)).ToList())
            {
                _watchers.Remove(gone, out var watcher);
                watcher!.Dispose();
            }

            // a directory that does not exist yet cannot be watched: it is looked for again after every run
            var unwatched = new List<string>();
            foreach (var directory in directories)
            {
                if (_watchers.ContainsKey(directory))
                {
                    continue;
                }

                if (!Directory.Exists(directory))
                {
                    unwatched.AddRange(files.Where(file => Paths.Equals(Path.GetDirectoryName(file), directory)));
                    continue;
                }

                var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime };
                watcher.Changed += OnChange;
                watcher.Created += OnChange;
                watcher.Renamed += OnChange;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(directory, watcher);
                changed = true;
            }

            unwatched.Sort(StringComparer.Ordinal);
            changed |= !unwatched.SequenceEqual(_unwatched, Paths);
            _unwatched = unwatched;
            return changed;
        }

        /// <summary>"watching 2 file(s)", and the files whose directory is not there to be watched.</summary>
        public string Describe()
            => $"watching {_files.Count - _unwatched.Count} file(s)" + (_unwatched.Count == 0 ? "" : $" (not {string.Join(", ", _unwatched)}: its directory does not exist yet; it is looked for again after the next run)");

        private void OnChange(object sender, FileSystemEventArgs e)
        {
            if (!_files.Contains(Path.GetFullPath(e.FullPath)))
            {
                return;
            }

            try
            {
                signal.Release();
            }
            catch (ObjectDisposedException)
            {
                // an event that was already on its way when watching stopped
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var watcher in _watchers.Values)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }
}
