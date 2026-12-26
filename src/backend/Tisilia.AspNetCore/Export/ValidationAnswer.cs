using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;

namespace Tisilia.AspNetCore.Export;

/// <summary>
/// What ASP.NET Core answers in place of the handler when an argument breaks a validation rule: status 400 with the validation problem
/// details. The types of the client do not hold the rules, so a call can get this answer, and reads it where the contract has it. Nor do
/// they ask for a member that System.Text.Json reads the body without, although a [Required] refuses the null that the server then holds.
/// </summary>
internal static class ValidationAnswer
{
    private const string Problem = "application/problem+json";

    /// <summary>
    /// Whether a call of the operation can get the answer, and none of its responses is that. <paramref name="declared"/> has the media
    /// types of its 400 cases that read problem details: a 400 of the application's own does not. <paramref name="isNullWhenLeftOut"/>:
    /// whether the body can leave a member out, for which the server then holds null.
    /// </summary>
    public static bool IsUndeclared(IReadOnlySet<string> declared, Func<PropertyInfo, bool>? isNullWhenLeftOut, ApiDescription description, RouteEndpoint endpoint, MethodInfo? handler, IServiceProvider services)
        => MediaType(isNullWhenLeftOut, description, endpoint, handler, services) is { } answer && !declared.Contains(answer);

    /// <summary>The media type of the answer, or null when nothing that the client can send makes ASP.NET Core write it.</summary>
    private static string? MediaType(Func<PropertyInfo, bool>? isNullWhenLeftOut, ApiDescription description, RouteEndpoint endpoint, MethodInfo? handler, IServiceProvider services)
    {
        if (description.ActionDescriptor is ControllerActionDescriptor action)
        {
            // ModelStateInvalidFilter with the factory of ApiBehaviorOptionsSetup (aspnetcore v11.0.1); what a factory of the application
            // answers is not known
            var behavior = services.GetRequiredService<IOptions<ApiBehaviorOptions>>().Value;
            var models = services.GetRequiredService<IModelMetadataProvider>();
            // among the rules is the [Required] that MVC itself gives a reference which is not nullable (DataAnnotationsMetadataProvider)
            bool IsRequired(PropertyInfo property) => models.GetMetadataForType(property.ReflectedType!) is var owner && owner.Properties[property.Name] is { } member
                && MvcModels.BoundThrough(owner, member).ValidatorMetadata.OfType<RequiredAttribute>().Any();
            // [ValidateNever] is for a member of a model, or for all of them when their type has it. It has no effect on the type itself or
            // on what the action binds (DefaultValidationMetadataProvider, ValidationVisitor.VisitChildren)
            RuleSearch Model(bool body) => new(_ => true, (member, _) => member.IsDefined(typeof(ValidateNeverAttribute), inherit: true)
                || (member is PropertyInfo { ReflectedType: { } container } && container.IsDefined(typeof(ValidateNeverAttribute))), property => property.ReflectedType!,
                (property, _) => body && isNullWhenLeftOut?.Invoke(property) == true && IsRequired(property));
            return !behavior.SuppressModelStateInvalidFilter && SelectedEndpoints.IsApiController(action)
                && behavior.InvalidModelStateResponseFactory.Method.Module.Assembly == typeof(ApiBehaviorOptions).Assembly
                && description.ParameterDescriptions.Select(p => (Bound: p.ParameterDescriptor, Body: p.Source == BindingSource.Body)).Distinct().Any(p => p.Bound switch
                {
                    IParameterInfoParameterDescriptor { ParameterInfo: { } parameter } => Model(p.Body).CanRefuse(parameter),
                    IPropertyInfoParameterDescriptor { PropertyInfo: { } property } => Model(p.Body).CanRefuse(property),
                    _ => false,
                }) ? Problem : null;
        }

        // ValidationEndpointFilterFactory (aspnetcore v11.0.1): the filter that AddValidation adds to a route handler
        var options = services.GetService<IOptions<ValidationOptions>>()?.Value;
        if (handler is null || options is not { Resolvers.Count: > 0 } || endpoint.Metadata.GetMetadata<IDisableValidationMetadata>() is not null)
        {
            return null;
        }

        // [SkipValidation] is for a member or a parameter, or for all that have the type with it, but not for the items of a collection
        // (ITypeSymbolExtensions of its generator)
        RuleSearch Known(ParameterInfo argument) => new(type => options.TryGetValidatableTypeInfo(type, out _),
            (member, type) => member.IsDefined(typeof(SkipValidationAttribute), inherit: true) || type.IsDefined(typeof(SkipValidationAttribute)) || IsNotRead(member),
            property => property.DeclaringType!,
            (property, parameter) => (property.IsDefined(typeof(RequiredAttribute)) || parameter?.IsDefined(typeof(RequiredAttribute)) == true)
                // the members of an [AsParameters] argument are arguments of their own
                && !(argument.IsDefined(typeof(AsParametersAttribute)) && property.ReflectedType == argument.ParameterType) && isNullWhenLeftOut?.Invoke(property) == true);
        // a service has no description, and an [AsParameters] argument one for each of its members
        var sent = handler.GetParameters().Where(p => p.IsDefined(typeof(AsParametersAttribute)) || description.ParameterDescriptions.Any(d => d.ParameterDescriptor?.Name == p.Name));
        return !sent.Any(p => options.TryGetValidatableParameterInfo(p, out _) && Known(p).CanRefuse(p)) ? null
            // without a problem details service the filter returns the details as a value, which is written as any other value is
            : services.GetService<IProblemDetailsService>() is null ? "application/json" : Problem;
    }

    /// <summary>A member that System.Text.Json does not read is not validated by the filter of a minimal API.</summary>
    private static bool IsNotRead(ICustomAttributeProvider member) => member.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true)
        is [JsonIgnoreAttribute { Condition: JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenReading }];

    /// <summary>
    /// Looks for a rule that a value of a parameter or a property can break, through the types that a framework validates and without the
    /// members it skips. The parameter of a record's constructor has the attributes of its property, and <paramref name="constructed"/> is
    /// the type whose constructor the framework reads. <paramref name="refusesWhenLeftOut"/>: a request without the member breaks its [Required].
    /// </summary>
    private sealed class RuleSearch(Func<Type, bool> validates, Func<ICustomAttributeProvider, Type, bool> skips, Func<PropertyInfo, Type> constructed, Func<PropertyInfo, ParameterInfo?, bool> refusesWhenLeftOut)
    {
        private readonly HashSet<Type> _seen = [];
        private readonly NullabilityInfoContext _nullability = new();

        public bool CanRefuse(ParameterInfo parameter) =>
            parameter.GetCustomAttributes<ValidationAttribute>().Any(rule => CanRefuse(rule, parameter.ParameterType, () => _nullability.Create(parameter))) || Holds(parameter.ParameterType);

        public bool CanRefuse(PropertyInfo property) =>
            property.GetCustomAttributes<ValidationAttribute>().Any(rule => CanRefuse(rule, property.PropertyType, () => _nullability.Create(property))) || Holds(property.PropertyType);

        private static bool CanRefuse(ValidationAttribute rule, Type type, Func<NullabilityInfo> nullability) => rule switch
        {
            // refuses null, which the client sends where the type has it, and the empty string
            RequiredAttribute required => (type == typeof(string) && !required.AllowEmptyStrings)
                || (type.IsValueType ? Nullable.GetUnderlyingType(type) is not null : nullability().ReadState != NullabilityState.NotNull),
            // says how to show a value; the attributes derived from it check one
            DataTypeAttribute => rule.GetType() != typeof(DataTypeAttribute),
            _ => true,
        };

        private bool MemberCanRefuse(PropertyInfo property)
        {
            var parameter = constructed(property).GetConstructors().SelectMany(c => c.GetParameters()).FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            return !skips(property, property.PropertyType) && (parameter is null || !skips(parameter, parameter.ParameterType))
                && (CanRefuse(property) || (parameter is not null && CanRefuse(parameter)) || refusesWhenLeftOut(property, parameter));
        }

        private bool Holds(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            // of a collection, both frameworks validate the items
            if (type != typeof(string) && type.GetInterfaces().Prepend(type).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)) is { } items)
            {
                return Holds(items.GetGenericArguments()[0]);
            }

            return _seen.Add(type) && validates(type) && (typeof(IValidatableObject).IsAssignableFrom(type) || type.IsDefined(typeof(ValidationAttribute))
                || type.GetProperties().Any(p => p.GetMethod is { IsPublic: true, IsStatic: false } && p.GetIndexParameters().Length == 0 && MemberCanRefuse(p))
                || type.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false).Any(d => Holds(d.DerivedType)));
        }
    }
}
