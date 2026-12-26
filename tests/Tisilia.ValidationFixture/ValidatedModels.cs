using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.Validation;

namespace Tisilia.ValidationFixture;

public sealed record CheckedLine
{
    [Range(1, 5)]
    public int Count { get; init; }
}

public sealed record UncheckedLine(int Count);

/// <summary>A service, which nothing validates.</summary>
public sealed class CheckedService
{
    [Range(1, 5)]
    public int Count { get; set; } = 9;
}

public sealed record CheckedOrder(IReadOnlyList<CheckedLine> Lines);

public sealed record UncheckedOrder(UncheckedLine Line, string Name);

[JsonDerivedType(typeof(CheckedBoat), "boat"), JsonDerivedType(typeof(UncheckedCar), "car")]
public abstract class CheckedVehicle;

public sealed class CheckedBoat : CheckedVehicle
{
    [Range(1, 5)]
    public int Length { get; set; }
}

public sealed class UncheckedCar : CheckedVehicle;

public sealed class CheckedByItself : IValidatableObject
{
    public int Count { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => Count > 5 ? [new ValidationResult("too many", [nameof(Count)])] : [];
}

public sealed record NeedsNullableName([Required] string? Name);

public sealed record NeedsName([Required] string Name);

public sealed record NeedsNullableLine([Required] UncheckedLine? Line);

public sealed record NeedsNullableCount([Required] int? Count);

/// <summary>Rules that no value of the client's types breaks.</summary>
public sealed record Unbreakable([Required] int Count, [Required][property: JsonRequired] UncheckedLine Line, [DataType(DataType.Date)] string Day);

/// <summary>The type of the client asks for no line, which System.Text.Json reads the body without.</summary>
public sealed record NeedsLine([Required] UncheckedLine Line);

/// <summary>A request without the line leaves one there.</summary>
public sealed class NeedsLineOrDefault
{
    [Required]
    public UncheckedLine Line { get; set; } = new(1);
}

/// <summary>MVC requires both, and System.Text.Json as well.</summary>
public sealed class NeededOrder
{
    public required UncheckedLine Line { get; set; }

    public required string Name { get; set; }
}

/// <summary>A request without them leaves none null.</summary>
public sealed class DefaultedOrder
{
    public UncheckedLine Line { get; set; } = new(1);

    public string Name { get; set; } = "";

    public string? Note { get; set; }
}

public sealed record DefaultedName(int Count, string Name = "none");

/// <summary>A document may leave both out, and XmlSerializer makes the list all the same.</summary>
public class XmlOrder
{
    public string Name { get; set; } = null!;

    public List<string> Lines { get; set; } = null!;
}

public class XmlLines
{
    public List<string> Lines { get; set; } = null!;

    public string Name { get; set; } = "";
}

public sealed record HiddenRule(string? Name)
{
    [JsonIgnore, Range(1, 5)]
    public int Rank { get; init; }
}

public sealed record SkippedMember(string? Name)
{
    [SkipValidation]
    public CheckedLine? Line { get; init; }
}

public sealed record SkippedParameter(string? Name, [SkipValidation, ValidateNever] CheckedLine Line);

public record CheckedBase([Range(1, 5)] int Count);

/// <summary>Minimal APIs validate the parameter of the base, and MVC the one of this record, which has no rule.</summary>
public sealed record DerivedFromChecked(int Count, string? Name) : CheckedBase(Count);

[SkipValidation]
public sealed record SkippedLine
{
    [Range(1, 5)]
    public int Count { get; init; }
}

public sealed record SkippedOrder(SkippedLine Line, string Name);

public sealed class NeverChecked
{
    [ValidateNever]
    public CheckedLine Line { get; set; } = new();
}

[ValidateNever]
public sealed class NeverCheckedLine
{
    [Range(1, 5)]
    public int Count { get; set; }
}

[ValidateNever]
public sealed class NeverCheckedMembers : IValidatableObject
{
    [Range(1, 5)]
    public int Count { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => Count > 7 ? [new ValidationResult("too many", [nameof(Count)])] : [];
}
