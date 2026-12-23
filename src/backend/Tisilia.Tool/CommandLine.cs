namespace Tisilia.Tool;

/// <summary>
/// Minimal deterministic argument parser: <c>command [subcommand] --name value --flag</c>. No environment fallbacks. Each
/// command declares the options it takes (<see cref="Accept"/>); anything else on the command line is a usage error.
/// </summary>
public sealed class CommandLine
{
    /// <summary>The options every command takes.</summary>
    private static readonly string[] Global = ["format"];

    /// <summary>The options as given, each with its value: null for a flag, and for an option whose value is missing.</summary>
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _repeated = new(StringComparer.Ordinal);
    /// <summary>The option that takes a list and has another argument after its value: <c>--evidence a.json b.json</c>.</summary>
    private readonly string? _brokenList;
    private HashSet<string>? _accepted;
    private string _command = "";

    public CommandLine(string[] args)
    {
        var positional = new List<string>();
        string? list = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                positional.AddRange(args.Skip(i + 1));
                break;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                _brokenList ??= list;
                continue;
            }

            var name = arg[2..];
            string? value = null;
            var eq = name.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                (name, value) = (name[..eq], name[(eq + 1)..]);
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && !IsFlag(name))
            {
                value = args[++i];
            }

            list = value is not null && IsList(name) ? name : null;
            if (!_options.TryAdd(name, value))
            {
                _repeated.Add(name);
            }
        }

        Positional = positional;
    }

    // options that never take a value: the argument after one of them is not consumed as its value
    private static bool IsFlag(string name) => name is "allow-execute-project" or "allow-execute-adapters" or "allow-execute-binders" or "allow-execute-build" or "check" or "force" or "help" or "no-build" or "version" or "write";

    private static bool IsList(string name) => name is "evidence" or "operation" or "trusted-issuer";

    public IReadOnlyList<string> Positional { get; }

    /// <summary>
    /// Declares the options the command about to run takes (besides <c>--format</c>, which every command takes). An option on
    /// the command line that it does not take is a usage error: a mistyped <c>--evidnce</c> would otherwise run the command
    /// without evidence, and a mistyped <c>--timout</c> with the default timeout, with nothing to notice it by. So is an option
    /// given twice or without its value, a flag given one, and an argument that belongs to no option.
    /// </summary>
    public CommandLine Accept(string command, params string[] names)
    {
        var accepted = new HashSet<string>(names, StringComparer.Ordinal);
        accepted.UnionWith(Global);
        var unknown = _options.Keys.Where(name => !accepted.Contains(name)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            var named = string.Join(", ", unknown.Select(name => Closest(name, accepted) is { } close ? $"--{name} (did you mean --{close}?)" : "--" + name));
            throw new UsageException($"'{command}' does not take {named}; its options are {string.Join(" ", accepted.Order(StringComparer.Ordinal).Select(name => "--" + name))}");
        }

        const string ListForm = "with commas and without spaces";
        foreach (var (name, value) in _options.OrderBy(option => option.Key, StringComparer.Ordinal))
        {
            if (_repeated.Contains(name))
            {
                throw new UsageException($"--{name} is given more than once" + (IsList(name) ? $"; write its values as one list, {ListForm}" : ""));
            }

            if (IsFlag(name) && value is not (null or "true" or "1" or "false" or "0"))
            {
                throw new UsageException($"--{name} takes no value, but is given '{value}'");
            }

            if (!IsFlag(name) && string.IsNullOrWhiteSpace(value))
            {
                throw new UsageException($"--{name} needs a value");
            }
        }

        var stray = Positional.Skip(command.Split(' ').Length).Select(argument => $"'{argument}'").ToList();
        if (stray.Count > 0)
        {
            throw new UsageException($"'{command}' does not take {string.Join(", ", stray)}" + (_brokenList is null ? "" : $"; write the values of --{_brokenList} as one list, {ListForm}"));
        }

        _accepted = accepted;
        _command = command;
        return this;
    }

    public string? Option(string name) => _options.GetValueOrDefault(Declared(name));

    public bool Flag(string name) => _options.TryGetValue(Declared(name), out var value) && value is null or "true" or "1";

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
