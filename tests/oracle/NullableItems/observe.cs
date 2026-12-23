#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property TreatWarningsAsErrors=false
#:property NoWarn=$(NoWarn);IL2026;IL2070;IL2075;IL3050;CS8619
// What System.Text.Json does with a null item of a List<string> under RespectNullableAnnotations, where the C# compiler records
// whether an item may be null, and what NullabilityInfoContext tells of it. Run: dotnet run tests/oracle/NullableItems/observe.cs
using System.Collections;
using System.Reflection;
using System.Text.Json;

Console.WriteLine("== a null in a List<string>, and in a string for comparison");
var options = new JsonSerializerOptions { RespectNullableAnnotations = true };
foreach (var json in new[] { """{"Items":[null],"Name":"a"}""", """{"Items":[],"Name":null}""" })
{
    Console.WriteLine($"read  {json,-28} -> {Try(() => JsonSerializer.Deserialize<Named>(json, options)!.Items.Count + " item(s)")}");
}

Console.WriteLine($"write {"an item that is null",-28} -> {Try(() => JsonSerializer.Serialize(new Named { Items = [null!], Name = "a" }, options))}");
Console.WriteLine($"write {"a member that is null",-28} -> {Try(() => JsonSerializer.Serialize(new Named { Items = [], Name = null! }, options))}");

// one flag for a reference type, an array, a type parameter and a generic value type, then those inside: 0 none, 1 without ?, 2 with ?
Console.WriteLine("== recorded for members, and on a type for its base type");
foreach (var type in new[] { typeof(Members<>), typeof(Unannotated) })
{
    foreach (var property in type.GetProperties())
    {
        Console.WriteLine($"{type.Name + "." + property.Name,-30} {Flags(property.CustomAttributes, property.DeclaringType)}");
    }
}

foreach (var type in new[] { typeof(NullTags), typeof(Tags), typeof(Rows<>), typeof(OwnList) })
{
    Console.WriteLine($"{type.Name + " : " + type.BaseType!.Name,-30} {Flags(type.CustomAttributes, null)}");
}

Console.WriteLine("== recorded for the return value of a lambda");
foreach (var (written, handler) in new (string, Delegate)[]
{
    ("List<string?> () => …", List<string?> () => []),
    ("() => new List<string?>()", () => new List<string?>()),
    ("() => Nulls()", () => Source.Nulls()),
    ("async () => Nulls()", async () => { await Task.Yield(); return Source.Nulls(); }),
    ("() => Wrap(Nulls())", () => Source.Wrap(Source.Nulls())),
    ("Wrapped<List<string?>> () => …", Wrapped<List<string?>> () => Source.Wrap(Source.Nulls())),
    ("() => new { Items = Nulls() }", () => new { Items = Source.Nulls() }),
})
{
    Console.WriteLine($"{written,-32} {Flags(handler.Method.ReturnParameter.CustomAttributes, null)}");
}

Console.WriteLine("== NullabilityInfoContext");
var context = new NullabilityInfoContext();
foreach (var type in new[] { typeof(Members<string>), typeof(Holder) })
{
    foreach (var property in type.GetProperties())
    {
        Console.WriteLine($"{type.Name + "." + property.Name,-30} {Describe(context.Create(property))}");
    }
}

static string Try(Func<string> run)
{
    try
    {
        return run();
    }
    catch (JsonException e)
    {
        return "refused: " + e.Message.Split(". Path")[0];
    }
}

// the NullableAttribute of the reference, or else the NullableContextAttribute of the type around it
static string Flags(IEnumerable<CustomAttributeData> attributes, Type? around)
{
    var own = attributes.FirstOrDefault(a => a.AttributeType.Name == "NullableAttribute")?.ConstructorArguments[0].Value;
    if (own is IEnumerable<CustomAttributeTypedArgument> each)
    {
        return string.Join(",", each.Select(a => a.Value));
    }

    var context = around?.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "NullableContextAttribute")?.ConstructorArguments[0].Value;
    return own is not null ? $"{own} (for all)" : context is not null ? $"{context} (from the type)" : "nothing";
}

static string Describe(NullabilityInfo info)
{
    var inside = info.ElementType is { } element ? [element] : info.GenericTypeArguments;
    return info.Type.Name.Split('`')[0] + (info.ReadState == NullabilityState.NotNull ? "" : info.ReadState == NullabilityState.Nullable ? "?" : " (unknown)")
        + (inside.Length == 0 ? "" : "<" + string.Join(", ", inside.Select(Describe)) + ">");
}

public sealed class Named
{
    public required List<string> Items { get; set; }
    public required string Name { get; set; }
}

public class Members<T>
{
    public List<string> Plain { get; set; } = [];
    public List<string?> Nulls { get; set; } = [];
    public Dictionary<string, List<string?>?> Nested { get; set; } = [];
    public string?[] Array { get; set; } = [];
    public KeyValuePair<int, string?> Pair { get; set; }
    public List<int?> Values { get; set; } = [];
    public List<T> Items { get; set; } = [];
    public List<T?> Optional { get; set; } = [];
}

#nullable disable
public class Unannotated
{
    public List<string> Items { get; set; } = [];
}
#nullable restore

public class NullTags : List<string?>;

public class Tags : List<string>;

public class Rows<T> : List<List<T?>>;

/// <summary>Implements the interface itself: its base type is object, and an interface has no place for flags.</summary>
public class OwnList : IEnumerable<string?>
{
    public IEnumerator<string?> GetEnumerator() => Enumerable.Empty<string?>().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public class Holder
{
    public NullTags Tags { get; set; } = [];
}

public sealed record Wrapped<T>(T Value);

public static class Source
{
    public static List<string?> Nulls() => [null];

    public static Wrapped<T> Wrap<T>(T value) => new(value);
}
