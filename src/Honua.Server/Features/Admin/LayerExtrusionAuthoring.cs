// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Server.Features.Admin;

internal static class LayerExtrusionAuthoring
{
    private const int MaxReportedErrors = 10;

    // An invalid block is refused with 422 and the validator's stable codes, never silently dropped.
    internal static ProblemHttpResult? RefuseInvalidExtrusion(MetadataV2ExtrusionInfo? extrusion, MetadataV2Object resource)
    {
        if (extrusion is null)
        {
            return null;
        }

        var errors = MetadataV2ExtrusionValidator.Validate(extrusion, resource.SchemaFields);
        return errors.Count == 0
            ? null
            : Refusal("Invalid extrusion", $"The extrusion block is invalid: {string.Join(", ", errors)}.", errors[0]);
    }

    internal static ProblemHttpResult? RefuseInvalidSymbology(Symbology3D symbology, MetadataV2Object resource)
    {
        string[] errors =
        [
            .. MetadataV2Symbology3DValidator.Validate(symbology, resource.SchemaFields),
            .. SceneAttributeErrors(symbology, resource.SchemaFields)
        ];
        return errors.Length == 0 ? null : SymbologyRefusal(string.Join(" ", errors.Take(MaxReportedErrors)));
    }

    private static IEnumerable<string> SceneAttributeErrors(Symbology3D symbology, IReadOnlyList<MetadataV2Field> fields)
        => symbology.Rules
            .Select(rule => fields.FirstOrDefault(field => string.Equals(field.Name, rule.Attribute, StringComparison.OrdinalIgnoreCase)))
            .OfType<MetadataV2Field>()
            .Where(static field => !field.IsSceneAttribute())
            .Select(static field => $"symbology3D.rules.attribute '{field.Name}' must be a visible integer, bigInteger, double, float or string field.");

    internal static ProblemHttpResult SymbologyRefusal(string detail)
        => Refusal("Invalid 3D symbology", detail, MetadataV2Symbology3DValidator.InvalidCode);

    internal static MetadataV2ExtrusionInfo? NormalizeExtrusionUnit(MetadataV2ExtrusionInfo? extrusion)
    {
        if (extrusion is null)
        {
            return null;
        }

        MetadataV2VerticalUnits.TryNormalize(extrusion.Unit, out var unit);
        return extrusion with
        {
            Unit = unit,
            AdditionalProperties = null
        };
    }

    private static ProblemHttpResult Refusal(string title, string detail, string code)
        => TypedResults.Problem(
            title: title,
            detail: detail,
            statusCode: StatusCodes.Status422UnprocessableEntity,
            extensions: new Dictionary<string, object?> { ["code"] = code });
}
