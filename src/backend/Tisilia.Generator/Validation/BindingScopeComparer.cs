using Tisilia.Contract;

namespace Tisilia.Generator.Validation;

/// <summary>SV24 identifies a scope by its implementation, settings and unordered context entries.</summary>
internal sealed class BindingScopeComparer : IEqualityComparer<Binding>
{
    public static BindingScopeComparer Instance { get; } = new();

    public bool Equals(Binding? x, Binding? y) =>
        ReferenceEquals(x, y) || (x is not null && y is not null
            && x.Kind == y.Kind && x.Implementation == y.Implementation && x.SettingsDigest == y.SettingsDigest
            && x.Context.Count == y.Context.Count && Entries(x).SequenceEqual(Entries(y)));

    public int GetHashCode(Binding binding)
    {
        var hash = new HashCode();
        hash.Add(binding.Kind);
        hash.Add(binding.Implementation);
        hash.Add(binding.SettingsDigest);
        foreach (var entry in Entries(binding))
        {
            hash.Add(entry);
        }

        return hash.ToHashCode();
    }

    private static IEnumerable<BindingContextEntry> Entries(Binding binding) =>
        binding.Context.OrderBy(entry => entry.Name, StringComparer.Ordinal);
}
