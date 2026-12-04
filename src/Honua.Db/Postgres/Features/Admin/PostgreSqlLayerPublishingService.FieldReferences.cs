// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Db.Postgres.Features.Admin;

// Layer metadata that names a published field keeps the name only while the field is still published with a type
// that suits it, so removing or retyping a field never leaves the metadata graph pointing at it.
internal sealed partial class PostgreSqlLayerPublishingService
{
    internal static MetadataV2Object WithFieldReferencesReconciled(MetadataV2Object resource)
    {
        var fields = resource.SchemaFields;
        var declared = new HashSet<string>(fields.Select(static field => field.Name), StringComparer.OrdinalIgnoreCase);
        return resource with
        {
            Temporal = ReconcileTemporal(resource.Temporal, fields),
            Display = resource.Display is { } display
                ? display with { DisplayField = KeepDeclaredField(declared, display.DisplayField) }
                : null,
            Editing = resource.Editing is { } editing ? ReconcileEditingFields(editing, declared) : null,
            Subtypes = ReconcileSubtypes(resource.Subtypes, declared),
            AttributeRules = [.. resource.AttributeRules.Where(rule =>
                rule.Type != MetadataV2AttributeRuleType.Calculation || KeepDeclaredField(declared, rule.FieldName) is not null)],
            Symbology3D = ReconcileSymbology(resource.Symbology3D, declared),
            Extrusion = ReconcileExtrusion(resource.Extrusion, fields),
        };
    }

    private static MetadataV2ObjectTemporal? ReconcileTemporal(MetadataV2ObjectTemporal? temporal, IReadOnlyList<MetadataV2Field> fields)
    {
        if (temporal is null)
        {
            return null;
        }

        var declared = new HashSet<string>(fields.Select(static field => field.Name), StringComparer.OrdinalIgnoreCase);
        var start = KeepTemporalField(fields, temporal.StartTimeField);
        var end = KeepTemporalField(fields, temporal.EndTimeField);
        var track = KeepDeclaredField(declared, temporal.TrackIdField);
        return start is null && end is null && track is null
            ? null
            : temporal with { StartTimeField = start, EndTimeField = end, TrackIdField = track };
    }

    private static MetadataV2ObjectEditing ReconcileEditingFields(MetadataV2ObjectEditing editing, HashSet<string> declared)
        => editing with
        {
            GlobalIdField = KeepDeclaredField(declared, editing.GlobalIdField),
            CreatorField = KeepDeclaredField(declared, editing.CreatorField),
            CreatedAtField = KeepDeclaredField(declared, editing.CreatedAtField),
            EditorField = KeepDeclaredField(declared, editing.EditorField),
            UpdatedAtField = KeepDeclaredField(declared, editing.UpdatedAtField)
        };

    private static MetadataV2Subtypes? ReconcileSubtypes(MetadataV2Subtypes? subtypes, HashSet<string> declared)
        => subtypes is null || KeepDeclaredField(declared, subtypes.SubtypeField) is null
            ? null
            : subtypes with
            {
                Subtypes = [.. subtypes.Subtypes.Select(subtype => subtype with
                {
                    FieldOverrides = subtype.FieldOverrides
                        .Where(entry => declared.Contains(entry.Key))
                        .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase)
                })]
            };

    private static Symbology3D? ReconcileSymbology(Symbology3D? symbology, HashSet<string> declared)
    {
        if (symbology is null)
        {
            return null;
        }

        var rules = symbology.Rules.Where(rule => declared.Contains(rule.Attribute)).ToArray();
        return rules.Length == symbology.Rules.Count ? symbology : symbology with { Rules = rules };
    }

    private static MetadataV2ExtrusionInfo? ReconcileExtrusion(MetadataV2ExtrusionInfo? extrusion, IReadOnlyList<MetadataV2Field> fields)
        => extrusion is not null && MetadataV2ExtrusionValidator.Validate(extrusion, fields).Count > 0 ? null : extrusion;
}
