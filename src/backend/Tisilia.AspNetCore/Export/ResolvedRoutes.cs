using System.Globalization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Tisilia.Contract;

namespace Tisilia.AspNetCore.Export;

internal static class ResolvedRoutes
{
    public static RoutePlan Build(RoutePattern pattern, IReadOnlyList<Parameter> parameters, ParameterPolicyFactory policyFactory)
    {
        return new RoutePlan
        {
            Segments = pattern.PathSegments.Select(segment => new RouteSegment
            {
                Parts = segment.Parts.Select<RoutePatternPart, RoutePart>(part => part switch
                {
                    RoutePatternLiteralPart literal => new RouteLiteral { Value = literal.Content },
                    RoutePatternSeparatorPart separator => new RouteSeparator { Value = separator.Content },
                    RoutePatternParameterPart parameter => Parameter(parameter),
                    _ => throw new NotSupportedException("Unknown resolved route part"),
                }).ToArray(),
            }).ToArray(),
        };

        RouteParameter Parameter(RoutePatternParameterPart part)
        {
            var parameter = parameters.SingleOrDefault(p => p.Location == ParameterLocation.Path && p.Name.Equals(part.Name, StringComparison.OrdinalIgnoreCase))
                ?? throw new NotSupportedException($"route value '{part.Name}' has no parameter");
            foreach (var policy in part.ParameterPolicies)
            {
                // Resolve policies, but do not call TransformOutbound: the client supplies the incoming route value.
                // Outbound transformers apply to LinkGenerator, not to binding this explicit parameter in a request.
                _ = policyFactory.Create(part, policy);
            }
            var hasDefault = pattern.Defaults.TryGetValue(part.Name, out var value);
            if (value is not null && value is not (string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or Guid))
            {
                throw new NotSupportedException($"the default of route value '{part.Name}' is a {value.GetType().Name}, not text, a number, a boolean or a Guid");
            }
            return new RouteParameter
            {
                ParameterId = parameter.Id,
                Name = part.Name,
                Optional = part.IsOptional,
                CatchAll = !part.IsCatchAll ? CatchAllKind.None : part.EncodeSlashes ? CatchAllKind.EncodeSlashes : CatchAllKind.PreserveSlashes,
                HasDefault = hasDefault,
                DefaultValue = hasDefault ? Convert.ToString(value, CultureInfo.InvariantCulture) : null,
                Policies = part.ParameterPolicies.Select(p => p.Content ?? p.ParameterPolicy?.GetType().FullName ?? throw new NotSupportedException("Unresolved route policy")).ToArray(),
            };
        }
    }
}
