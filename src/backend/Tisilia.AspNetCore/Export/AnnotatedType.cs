using System.Collections.ObjectModel;
using System.Reflection;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// A CLR type with the nullable annotations C# recorded where it is named: whether a value may be null, for the type and for each type
/// inside it (the generic arguments in order, or the element of an array). Reflection shows <c>List&lt;string&gt;</c> and
/// <c>List&lt;string?&gt;</c> as one type; the compiler writes the difference to the member, the parameter or the derived type that names
/// it (NullableAttribute and NullableContextAttribute, dotnet/roslyn docs/features/nullable-metadata.md). This reads those attributes
/// itself, because <see cref="NullabilityInfoContext"/> reads no base types and answers "nullable" for both <c>List&lt;T&gt;</c> and
/// <c>List&lt;T?&gt;</c> of a <c>Page&lt;string&gt;</c> (observed on .NET 11).
/// </summary>
internal sealed class AnnotatedType
{
    private const byte Oblivious = 0;
    private const byte NotAnnotated = 1;

    private AnnotatedType(Type type, bool mayBeNull, IReadOnlyList<AnnotatedType> arguments)
    {
        Type = type;
        MayBeNull = mayBeNull;
        Arguments = arguments;
    }

    public Type Type { get; }

    /// <summary>A reference written with <c>?</c>, or in code without annotations. Never for a value type: <see cref="Nullable{T}"/> is a type of its own.</summary>
    public bool MayBeNull { get; }

    /// <summary>The generic arguments in the order of <see cref="Type.GetGenericArguments"/>, or the element of an array.</summary>
    public IReadOnlyList<AnnotatedType> Arguments { get; }

    /// <summary>Whether a type inside this one may be null: what tells it from the same CLR type written without <c>?</c>.</summary>
    public bool HoldsNull => Arguments.Any(a => a.MayBeNull || a.HoldsNull);

    /// <summary>A type named where C# records no annotation (<c>Produces&lt;T&gt;()</c>, <c>typeof</c>): as written without any <c>?</c>.</summary>
    public static AnnotatedType Plain(Type type) => new(type, mayBeNull: false, Inner(type).Select(Plain).ToArray());

    /// <summary>A type whose annotations cannot be read: every reference in it may be null.</summary>
    public static AnnotatedType Unknown(Type type) => new(type, !type.IsValueType, Inner(type).Select(Unknown).ToArray());

    /// <summary>The type of a parameter.</summary>
    public static AnnotatedType Of(ParameterInfo parameter)
    {
        // a member of an [AsParameters] type: ASP.NET Core hands it out as a parameter whose member is the property
        if (parameter.Member is PropertyInfo { DeclaringType: { } owner } property)
        {
            return Plain(owner).Member(property, null);
        }

        return parameter.Member is MethodBase { DeclaringType: { } declaring } ? Plain(declaring).Parameter(parameter) : Unknown(parameter.ParameterType);
    }

    /// <summary>
    /// The type a handler returns. <paramref name="nulls"/> has the annotations of a lambda that the assembly lacks, where Tisilia's source
    /// generator read them (<see cref="ResponseInference.ReturnedNulls"/>). The compiler records an inferred type only in part — none for the
    /// argument of a generic method, <c>TypedResults.Ok(list)</c> — so without the generator what it leaves open counts as written without
    /// <c>?</c>, as a type named in metadata does. Nothing is recorded of a value with an anonymous type in it either (observed), and no
    /// return type can be declared to say more: there every reference may be null.
    /// </summary>
    public static AnnotatedType Returned(MethodInfo handler, string? nulls)
    {
        if (nulls is not null)
        {
            var next = 0;
            return Unknown(handler.ReturnType).Read(handler.ReturnType, handler.ReturnType, new(Oblivious, [.. nulls.Select(n => (byte)(n - '0'))]), ref next);
        }

        var inferred = IsLambda(handler) && !HoldsAnonymous(handler.ReturnType);
        return handler.DeclaringType is { } declaring ? Plain(declaring).Parameter(handler.ReturnParameter, inferred) : Unknown(handler.ReturnType);
    }

    /// <summary>Whether the method is a lambda, by the name the C# compiler gives it.</summary>
    public static bool IsLambda(MethodInfo method) => method.Name.Contains(">b__", StringComparison.Ordinal);

    /// <summary>
    /// The body type of a response as the handler's return type names it: the type itself, or inside a task, ActionResult&lt;T&gt; or a
    /// result object (<c>Results&lt;Ok&lt;List&lt;string?&gt;&gt;, NotFound&gt;</c>). Two results of the same body type count together. A
    /// type the return type does not name is one that only metadata names.
    /// </summary>
    public static AnnotatedType Response(MethodInfo? handler, string? nulls, Type body)
    {
        var named = handler is null ? [] : Bodies(Returned(handler, nulls), body).ToArray();
        return named.Length == 0 ? Plain(body) : named.Aggregate((a, b) => a.Or(b));
    }

    private static IEnumerable<AnnotatedType> Bodies(AnnotatedType returned, Type body)
    {
        if (returned.Type == body)
        {
            return [returned];
        }

        return Wraps(returned.Type) ? returned.Arguments.SelectMany(a => Bodies(a, body)) : [];

        static bool Wraps(Type type)
        {
            var definition = Definition(type);
            return definition == typeof(Task<>) || definition == typeof(ValueTask<>) || definition == typeof(Microsoft.AspNetCore.Mvc.ActionResult<>)
                || typeof(Microsoft.AspNetCore.Http.IResult).IsAssignableFrom(type);
        }
    }

    /// <summary>The type of a member of this type, with what this type closes the member's type parameters with. <paramref name="read"/>: the constructor parameter the member is read into, if it is.</summary>
    public AnnotatedType Member(MemberInfo member, ParameterInfo? read)
    {
        if (read is { Member.DeclaringType: { } constructed })
        {
            return Declared(constructed).Parameter(read);
        }

        if (member.DeclaringType is not { } declaring || TypeOf(member) is not { } closed)
        {
            return Unknown(member is FieldInfo field ? field.FieldType : typeof(object));
        }

        var open = Definition(declaring);
        var definition = open == declaring ? member : open.GetMemberWithSameMetadataDefinitionAs(member);
        var next = 0;
        return Declared(declaring).Read(TypeOf(definition)!, closed, Flags(definition.GetCustomAttributesData(), definition), ref next);
    }

    /// <summary>
    /// The item of a collection or the value of a dictionary. A .NET collection holds what its type argument says, also as the base of the
    /// application's own type (<c>class Tags : List&lt;string?&gt;</c>). A type that implements the interfaces itself says nothing reflection
    /// can read, so its items may be null.
    /// </summary>
    public AnnotatedType Item(Type item, bool dictionary)
    {
        for (var type = this; type is not null; type = type.Base())
        {
            if (type.Type.IsArray)
            {
                return type.Arguments[0];
            }

            if (type.Type.IsGenericType && IsFramework(type.Type))
            {
                return type.FrameworkItem(item, dictionary) ?? Unknown(item);
            }
        }

        return Unknown(item);
    }

    /// <summary>The value a handler returns: what its task or its ActionResult&lt;T&gt; holds, or this type.</summary>
    public AnnotatedType Value() => Definition(Type) is var definition && (definition == typeof(Task<>) || definition == typeof(ValueTask<>) || definition == typeof(Microsoft.AspNetCore.Mvc.ActionResult<>)) ? Arguments[0].Value() : this;

    /// <summary>What a <see cref="Nullable{T}"/> holds, or this type.</summary>
    public AnnotatedType WithoutNullable() => Nullable.GetUnderlyingType(Type) is null ? this : Arguments[0];

    private AnnotatedType? FrameworkItem(Type item, bool dictionary)
    {
        var definition = Type.GetGenericTypeDefinition();
        foreach (var contract in definition.GetInterfaces().Prepend(definition))
        {
            if (!contract.IsGenericType)
            {
                continue;
            }

            var shape = contract.GetGenericTypeDefinition();
            var holds = dictionary
                ? shape == typeof(IDictionary<,>) || shape == typeof(IReadOnlyDictionary<,>) ? contract.GetGenericArguments()[1] : null
                : shape == typeof(IEnumerable<>) || shape == typeof(IAsyncEnumerable<>) ? contract.GetGenericArguments()[0] : null;
            if (holds is not null && Close(holds) is { } found && found.Type == item)
            {
                return found;
            }
        }

        // Memory<T> and ReadOnlyMemory<T>, which System.Text.Json writes as arrays, are no enumerables
        return !dictionary && Arguments is [{ } only] && only.Type == item ? only : null;
    }

    /// <summary>A type written with the type parameters of this type's definition, closed with the arguments; a .NET interface names it without <c>?</c>.</summary>
    private AnnotatedType? Close(Type open)
    {
        if (open.IsGenericParameter)
        {
            return Arguments[open.GenericParameterPosition];
        }

        if (!open.ContainsGenericParameters)
        {
            return Plain(open);
        }

        if (!open.IsGenericType)
        {
            return null;
        }

        var arguments = open.GetGenericArguments().Select(Close).OfType<AnnotatedType>().ToArray();
        return arguments.Length == open.GetGenericArguments().Length
            ? new(open.GetGenericTypeDefinition().MakeGenericType([.. arguments.Select(a => a.Type)]), mayBeNull: false, arguments)
            : null;
    }

    /// <summary>The base type or the type itself that declares a member; for an interface, whose base interfaces show no annotations, the type with unknown ones.</summary>
    private AnnotatedType Declared(Type declaring)
    {
        for (var type = this; type is not null; type = type.Base())
        {
            if (type.Type == declaring)
            {
                return type;
            }
        }

        return Unknown(declaring);
    }

    private AnnotatedType? Base()
    {
        if (Type.BaseType is not { } closed)
        {
            return null;
        }

        // the type's own NullableAttribute describes its base type; without one the base type has no annotations
        var definition = Definition(Type);
        var next = 0;
        return Read(definition.BaseType!, closed, Flags(definition.GetCustomAttributesData(), scope: null), ref next);
    }

    private AnnotatedType Parameter(ParameterInfo parameter, bool inferred = false)
    {
        if (parameter.ParameterType.IsByRef)
        {
            return Unknown(parameter.ParameterType.GetElementType()!);
        }

        var definition = (MethodBase)parameter.Member;
        if (definition.DeclaringType is { IsConstructedGenericType: true } declaring)
        {
            definition = (MethodBase)Definition(declaring).GetMemberWithSameMetadataDefinitionAs(definition);
        }

        if (definition is MethodInfo { IsGenericMethod: true } generic)
        {
            definition = generic.GetGenericMethodDefinition();
        }

        var open = parameter.Position < 0 ? ((MethodInfo)definition).ReturnParameter : definition.GetParameters()[parameter.Position];
        var next = 0;
        return Read(open.ParameterType, parameter.ParameterType, Flags(open.GetCustomAttributesData(), definition), ref next, inferred);
    }

    /// <summary>
    /// Reads one type reference: a flag for a reference type, an array, a type parameter and a generic value type, none for another value
    /// type or for <see cref="Nullable{T}"/> itself, and then the same for what is inside. <paramref name="open"/> is the reference as
    /// written, with the type parameters of the declaring type; <paramref name="closed"/> is what it is here.
    /// </summary>
    private AnnotatedType Read(Type open, Type closed, NullableFlags flags, ref int next, bool inferred = false)
    {
        if (open.IsGenericParameter)
        {
            var flag = flags[next++];
            // a generic method is closed by its caller, whose annotations are not recorded
            var argument = open.DeclaringMethod is null ? Arguments[open.GenericParameterPosition] : Plain(closed);
            return MayBe(flag, inferred) ? argument.OrNull() : argument;
        }

        if (Nullable.GetUnderlyingType(open) is { } underlying)
        {
            return new(closed, mayBeNull: false, [Read(underlying, Nullable.GetUnderlyingType(closed)!, flags, ref next, inferred)]);
        }

        if (!open.IsArray && !open.IsGenericType && open.IsValueType)
        {
            return new(closed, mayBeNull: false, []);
        }

        var mayBeNull = MayBe(flags[next++], inferred) && !closed.IsValueType;
        var inside = Inner(open).Zip(Inner(closed)).ToArray();
        var arguments = new AnnotatedType[inside.Length];
        for (var i = 0; i < inside.Length; i++)
        {
            arguments[i] = Read(inside[i].First, inside[i].Second, flags, ref next, inferred);
        }

        return new(closed, mayBeNull, arguments);
    }

    private static bool MayBe(byte flag, bool inferred) => flag != NotAnnotated && !(inferred && flag == Oblivious);

    private AnnotatedType OrNull() => MayBeNull || Type.IsValueType ? this : new(Type, mayBeNull: true, Arguments);

    private AnnotatedType Or(AnnotatedType other) => new(Type, MayBeNull || other.MayBeNull, Arguments.Zip(other.Arguments, (a, b) => a.Or(b)).ToArray());

    private static bool HoldsAnonymous(Type type) => ClrTypeMapper.IsAnonymous(type) || Inner(type).Any(HoldsAnonymous);

    private static Type[] Inner(Type type) => type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments();

    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    private static Type? TypeOf(MemberInfo member) => member switch
    {
        PropertyInfo property => property.PropertyType,
        FieldInfo field => field.FieldType,
        _ => null,
    };

    internal static bool IsFramework(Type type)
        => type.Assembly.GetName().Name?.StartsWith("System.", StringComparison.Ordinal) == true && type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true;

    /// <summary>
    /// The flags of a type reference: its NullableAttribute, one flag for all or one for each, or else the NullableContextAttribute of the
    /// closest declaration around it, from <paramref name="scope"/> outwards. Without either the code has no annotations.
    /// </summary>
    private static NullableFlags Flags(IList<CustomAttributeData> attributes, MemberInfo? scope)
    {
        if (Argument(attributes, "System.Runtime.CompilerServices.NullableAttribute") is { } own)
        {
            return own is ReadOnlyCollection<CustomAttributeTypedArgument> each ? new(Oblivious, [.. each.Select(a => (byte)a.Value!)]) : new((byte)own, null);
        }

        for (; scope is not null; scope = scope.DeclaringType)
        {
            if (Argument(scope.GetCustomAttributesData(), "System.Runtime.CompilerServices.NullableContextAttribute") is byte context)
            {
                return new(context, null);
            }
        }

        return new(Oblivious, null);

        static object? Argument(IList<CustomAttributeData> attributes, string name)
            => attributes.FirstOrDefault(a => a.AttributeType.FullName == name)?.ConstructorArguments is [{ } argument] ? argument.Value : null;
    }

    private readonly record struct NullableFlags(byte All, byte[]? Each)
    {
        public byte this[int index] => Each is null ? All : index < Each.Length ? Each[index] : Oblivious;
    }
}
