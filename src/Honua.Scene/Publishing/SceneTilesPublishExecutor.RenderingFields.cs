// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor
{
    // Extrusion and symbology read these fields whether or not the caller asked to publish them as attributes.
    // Their values shape the tiles, so a hidden field is refused.
    private static List<string> ResolveRenderingFields(MetadataV2Object resource, MetadataV2ExtrusionInfo? extrusion)
    {
        var fields = new[] { extrusion?.HeightField, extrusion?.BaseHeightField }
            .Concat(resource.Symbology3D?.Rules.Select(static rule => rule.Attribute) ?? [])
            .OfType<string>()
            .Where(static name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hidden = resource.SchemaFields.FirstOrDefault(
            field => field.Hidden && fields.Contains(field.Name, StringComparer.OrdinalIgnoreCase));
        return hidden is null
            ? fields
            : throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: The layer's extrusion or symbology uses the hidden field '{hidden.Name}', " +
                "which a scene would show to its readers.");
    }

    private static List<string> FindUnpublishedRuleFields(
        Symbology3D? symbology,
        IReadOnlyList<SceneAttributeSchema> attributeSchemas)
        => (symbology?.Rules ?? [])
            .Select(static rule => rule.Attribute)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(attribute => !attributeSchemas.Any(
                schema => string.Equals(schema.FieldName, attribute, StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static Dictionary<string, Symbology3DOperandKind> SymbologyOperandKinds(MetadataV2Object resource)
    {
        var kinds = new Dictionary<string, Symbology3DOperandKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            if (Symbology3DRuleOperands.KindOf(field.Type) is { } kind)
            {
                kinds.TryAdd(field.Name, kind);
            }
        }

        return kinds;
    }

    // A stored rule whose comparison does not fit its attribute's type has no style expression that matches
    // the baked colours, so it is skipped.
    private static Symbology3D? KeepApplicableRules(
        Symbology3D? symbology,
        Dictionary<string, Symbology3DOperandKind> operandKinds)
        => symbology is null
            ? null
            : symbology with
            {
                Rules = [.. symbology.Rules.Where(rule =>
                    !operandKinds.TryGetValue(rule.Attribute, out var kind) || Symbology3DRuleOperands.Applies(rule, kind))]
            };
}
