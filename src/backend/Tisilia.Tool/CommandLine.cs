namespace Tisilia.Tool;

/// <summary>
/// Minimal deterministic argument parser: <c>command [subcommand] --name value --flag</c>. No environment fallbacks. Each
/// command declares the options it takes (<see cref="Accept"/>); an option it does not take is a usage error.
/// </summary>
public sealed class CommandLine
{
    /// <summary>The options every command takes.</summary>
    private static readonly string[] Global = ["format"];

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    private HashSet<string>? _accepted;
    private string _command = "";

    public CommandLine(string[] args)
    {
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                positional.AddRange(args.Skip(i + 1));
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg[2..];
                var eq = name.IndexOf('=', StringComparison.Ordinal);
                if (eq >= 0)
                {
                    _options[name[..eq]] = name[(eq + 1)..];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && !IsFlag(name))
                {
                    _options[name] = args[++i];
                }
                else
                {
                    _flags.Add(name);
                }
            }
            else
            {
                positional.Add(arg);
            }
        }

        Positional = positional;
    }

    // options that never take a value: the argument after one of them is not consumed as its value
    private static bool IsFlag(string name) => name is "allow-execute-project" or "allow-execute-adapters" or "allow-execute-binders" or "allow-execute-build" or "force" or "help" or "no-build" or "version" or "write";

    public IReadOnlyList<string> Positional { get; }

    /// <summary>
    /// Declares the options the command about to run takes (besides <c>--format</c>, which every command takes). An option on
    /// the command line that it does not take is a usage error: a mistyped <c>--evidnce</c> would otherwise run the command
    /// without evidence, and a mistyped <c>--timout</c> with the default timeout, with nothing to notice it by.
    /// </summary>
    public CommandLine Accept(string command, params string[] names)
    {
        var accepted = new HashSet<string>(names, StringComparer.Ordinal);
        accepted.UnionWith(Global);
        var unknown = _options.Keys.Concat(_flags).Where(name => !accepted.Contains(name)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            var named = string.Join(", ", unknown.Select(name => Closest(name, accepted) is { } close ? $"--{name} (did you mean --{close}?)" : "--" + name));
            throw new UsageException($"'{command}' does not take {named}; its options are {string.Join(" ", accepted.Order(StringComparer.Ordinal).Select(name => "--" + name))}");
        }

        _accepted = accepted;
        _command = command;
        return this;
    }

    public string? Option(string name) => _options.GetValueOrDefault(Declared(name));

    public bool Flag(string name) => _flags.Contains(Declared(name)) || (_options.TryGetValue(name, out var v) && v is "true" or "1");

    public string Require(string name)
        => Option(name) ?? throw new UsageException($"missing required option --{name}");

    /// <summary>A whole-number option (digits only), or <paramref name="fallback"/> when it is absent; anything else is a usage error, never a silent default.</summary>
    public T WholeNumber<T>(string name, T fallback) where T : System.Numerics.IBinaryInteger<T>
        => Option(name) is not { } text ? fallback
            : T.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value
            : throw new UsageException($"--{name} '{text}' is not a whole number");

    /// <summary>A command that read an option it did not declare would refuse that option as unknown whenever it is given: a defect of the command, found by its first test.</summary>
    private string Declared(string name)
        => _accepted is null || _accepted.Contains(name) ? name : throw new InvalidOperationException($"'{_command}' reads --{name} without declaring it");

    /// <summary>The accepted option one or two edits away from <paramref name="name"/> (a typo), when there is exactly one closest.</summary>
    private static string? Closest(string name, IEnumerable<string> accepted)
    {
        var ranked = accepted.Select(candidate => (Candidate: candidate, Distance: EditDistance(name, candidate)))
            .Where(entry => entry.Distance <= 2 && entry.Distance < entry.Candidate.Length)
            .OrderBy(entry => entry.Distance)
            .ToList();
        return ranked.Count == 0 || (ranked.Count > 1 && ranked[0].Distance == ranked[1].Distance) ? null : ranked[0].Candidate;
    }

    private static int EditDistance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            previous = current;
        }

        return previous[b.Length];
    }
}

public sealed class UsageException(string message) : Exception(message);
