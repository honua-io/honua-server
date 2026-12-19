// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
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
            Editing = resource.Editing is { } editing ? ReconcileEditingFields(editing, fields) : null,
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

    private static readonly MetadataV2FieldType[] GlobalIdFieldTypes = [MetadataV2FieldType.Uuid];
    private static readonly MetadataV2FieldType[] EditorTrackingUserFieldTypes = [MetadataV2FieldType.String];

    private static MetadataV2ObjectEditing ReconcileEditingFields(MetadataV2ObjectEditing editing, IReadOnlyList<MetadataV2Field> fields)
        => editing with
        {
            GlobalIdField = KeepTypedField(fields, editing.GlobalIdField, GlobalIdFieldTypes),
            CreatorField = KeepTypedField(fields, editing.CreatorField, EditorTrackingUserFieldTypes),
            CreatedAtField = KeepTypedField(fields, editing.CreatedAtField, EditorTrackingTimeFieldTypes),
            EditorField = KeepTypedField(fields, editing.EditorField, EditorTrackingUserFieldTypes),
            UpdatedAtField = KeepTypedField(fields, editing.UpdatedAtField, EditorTrackingTimeFieldTypes)
        };

    private static string? KeepTypedField(
        IReadOnlyList<MetadataV2Field> fields,
        string? fieldName,
        MetadataV2FieldType[] allowedTypes)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return null;
        }

        var field = fields.FirstOrDefault(candidate =>
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        return field is not null && allowedTypes.Contains(field.Type) ? field.Name : null;
    }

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

    private static readonly MetadataV2FieldType[] EditorTrackingTimeFieldTypes =
    [
        MetadataV2FieldType.Date,
        MetadataV2FieldType.DateTime,
        MetadataV2FieldType.TimestampOffset,
        MetadataV2FieldType.String,
        MetadataV2FieldType.BigInteger,
        MetadataV2FieldType.Double
    ];

    private readonly record struct TrackingFieldRequest(
        string? RequestedName,
        string SlotName,
        MetadataV2FieldType[] AllowedTypes);

    private static LayerEditorTracking ResolvePublishedEditorTracking(
        LayerEditorTracking? requested, IReadOnlyList<LayerFieldInsert> fields)
    {
        if (requested is null || !requested.HasAny)
        {
            return new LayerEditorTracking();
        }

        return new LayerEditorTracking
        {
            CreatorField = ResolvePublishedTrackingField(fields, new(requested.CreatorField, "creatorField", [MetadataV2FieldType.String])),
            CreatedAtField = ResolvePublishedTrackingField(fields, new(requested.CreatedAtField, "createdAtField", EditorTrackingTimeFieldTypes)),
            EditorField = ResolvePublishedTrackingField(fields, new(requested.EditorField, "editorField", [MetadataV2FieldType.String])),
            UpdatedAtField = ResolvePublishedTrackingField(fields, new(requested.UpdatedAtField, "updatedAtField", EditorTrackingTimeFieldTypes))
        };
    }

    private static string? ResolvePublishedTrackingField(
        IReadOnlyList<LayerFieldInsert> fields,
        TrackingFieldRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RequestedName))
        {
            return null;
        }

        var field = fields.FirstOrDefault(candidate => candidate.Publishes(request.RequestedName));
        if (field is null || !request.AllowedTypes.Contains(field.Type))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                $"EditorTracking.{request.SlotName} must reference a published field of type {string.Join(", ", request.AllowedTypes)}.");
        }

        return field.Name;
    }
}
