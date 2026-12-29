// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Migration;

internal static class GeoservicesImportColumns
{
    internal const int MaxIdentifierLength = 63;

    // Lowercase PostgreSQL system columns fail CREATE TABLE and cannot be used as attribute names.
    private static readonly string[] PostgresSystemColumns = ["xmin", "xmax", "cmin", "cmax", "ctid", "tableoid"];

    internal static GeoservicesImportColumnMap Map(GeoservicesLayerInfo layerInfo)
    {
        ArgumentNullException.ThrowIfNull(layerInfo);
        var spatial = !string.IsNullOrEmpty(layerInfo.GeometryType);
        var used = new HashSet<string>(PostgresSystemColumns, StringComparer.Ordinal) { "objectid" };
        if (spatial)
        {
            used.Add("geom");
        }

        var columns = new List<GeoservicesImportColumn>();
        string? objectIdFieldName = null;
        var geometryFieldNames = new List<string>();
        foreach (var field in layerInfo.Fields)
        {
            if (field.IsObjectId)
            {
                objectIdFieldName ??= field.Name;
                continue;
            }

            if (GeoservicesImportService.IsGeometryField(field))
            {
                geometryFieldNames.Add(field.Name);
                continue;
            }

            var sanitized = field.Name.SanitizeFieldName();
            var columnName = sanitized;
            var renamed = false;
            if (used.Contains(columnName))
            {
                columnName = Disambiguate(sanitized, used);
                renamed = true;
            }

            used.Add(columnName);
            columns.Add(new GeoservicesImportColumn(field, sanitized, columnName, renamed));
        }

        return new GeoservicesImportColumnMap(columns, spatial)
        {
            ObjectIdFieldName = objectIdFieldName,
            GeometryFieldNames = geometryFieldNames
        };
    }

    internal static IEnumerable<string> DescribeChangedFields(GeoservicesLayerInfo layerInfo)
    {
        foreach (var column in Map(layerInfo).Columns.Where(static column => column.Renamed))
        {
            yield return $"Source field '{column.Field.Name}' was imported as column '{column.ColumnName}' because '{column.SanitizedName}' is reserved or already used.";
        }

        if (DeclaredGlobalIdField(layerInfo) is { } declared && !HoldsGlobalIds(declared))
        {
            yield return $"The source names '{declared.Name}' as its global ID field, but that field does not hold GUIDs, so it was imported as an ordinary field.";
        }
    }

    // A publication accepts only a GUID column, so a declared field of another type is passed over.
    internal static GeoservicesFieldInfo? ResolveGlobalIdField(GeoservicesLayerInfo layerInfo)
        => DeclaredGlobalIdField(layerInfo) is { } declared && HoldsGlobalIds(declared)
            ? declared
            : layerInfo.Fields.FirstOrDefault(static field => field.Type.Equals("esriFieldTypeGlobalID", StringComparison.OrdinalIgnoreCase));

    private static GeoservicesFieldInfo? DeclaredGlobalIdField(GeoservicesLayerInfo layerInfo)
        => string.IsNullOrWhiteSpace(layerInfo.GlobalIdField)
            ? null
            : layerInfo.Fields.FirstOrDefault(field => field.Name.Equals(layerInfo.GlobalIdField, StringComparison.OrdinalIgnoreCase));

    private static bool HoldsGlobalIds(GeoservicesFieldInfo field)
        => field.Type.Equals("esriFieldTypeGlobalID", StringComparison.OrdinalIgnoreCase)
            || field.Type.Equals("esriFieldTypeGUID", StringComparison.OrdinalIgnoreCase);

    internal static GeoservicesEditorTrackingResolution ResolveEditorTracking(
        GeoservicesLayerInfo layerInfo,
        GeoservicesImportColumnMap map)
    {
        if (layerInfo.EditFieldsInfo is not { HasAny: true } source)
        {
            return GeoservicesEditorTrackingResolution.Empty;
        }

        var missing = new List<string>();
        var context = new TrackingResolutionContext(layerInfo, map, missing);
        var creator = ResolveTrackingColumn(context, new TrackingSlotSpec("creatorField", source.CreatorField, IsCompatibleUserTrackingField));
        var createdAt = ResolveTrackingColumn(context, new TrackingSlotSpec("creationDateField", source.CreationDateField, IsCompatibleTimeTrackingField));
        var editor = ResolveTrackingColumn(context, new TrackingSlotSpec("editorField", source.EditorField, IsCompatibleUserTrackingField));
        var updatedAt = ResolveTrackingColumn(context, new TrackingSlotSpec("editDateField", source.EditDateField, IsCompatibleTimeTrackingField));

        var tracking = new LayerEditorTracking
        {
            CreatorField = creator,
            CreatedAtField = createdAt,
            EditorField = editor,
            UpdatedAtField = updatedAt
        };
        return new GeoservicesEditorTrackingResolution(
            tracking.HasAny ? tracking : null,
            missing.ToArray());
    }

    private readonly record struct TrackingSlotSpec(string SlotName, string? SourceFieldName, Func<string, bool> IsCompatibleType);

    private readonly record struct TrackingResolutionContext(
        GeoservicesLayerInfo LayerInfo,
        GeoservicesImportColumnMap Map,
        List<string> Missing);

    private static string? ResolveTrackingColumn(
        TrackingResolutionContext context,
        TrackingSlotSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.SourceFieldName))
        {
            return null;
        }

        var field = context.LayerInfo.Fields.FirstOrDefault(candidate =>
            !candidate.IsObjectId &&
            !GeoservicesImportService.IsGeometryField(candidate) &&
            candidate.Name.Equals(spec.SourceFieldName, StringComparison.OrdinalIgnoreCase));
        if (field is null || !spec.IsCompatibleType(field.Type))
        {
            context.Missing.Add($"{spec.SlotName} ({spec.SourceFieldName})");
            return null;
        }

        return context.Map.MapReference(field.Name);
    }

    private static bool IsCompatibleUserTrackingField(string esriFieldType)
        => esriFieldType.Equals("esriFieldTypeString", StringComparison.OrdinalIgnoreCase);

    private static bool IsCompatibleTimeTrackingField(string esriFieldType)
        => esriFieldType.Equals("esriFieldTypeDate", StringComparison.OrdinalIgnoreCase)
            || esriFieldType.Equals("esriFieldTypeDateOnly", StringComparison.OrdinalIgnoreCase)
            || esriFieldType.Equals("esriFieldTypeTimestampOffset", StringComparison.OrdinalIgnoreCase)
            || esriFieldType.Equals("esriFieldTypeString", StringComparison.OrdinalIgnoreCase)
            || esriFieldType.Equals("esriFieldTypeBigInteger", StringComparison.OrdinalIgnoreCase)
            || esriFieldType.Equals("esriFieldTypeDouble", StringComparison.OrdinalIgnoreCase);

    internal static Dictionary<string, MetadataV2FieldDomain> BuildFieldDomainMap(GeoservicesLayerInfo layerInfo)
    {
        var map = Map(layerInfo);
        var domains = new Dictionary<string, MetadataV2FieldDomain>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in layerInfo.Fields)
        {
            if (field.Domain is null || string.IsNullOrWhiteSpace(field.Name))
            {
                continue;
            }

            var key = field.IsObjectId
                ? "objectid"
                : GeoservicesImportService.IsGeometryField(field)
                    ? map.Spatial ? "geom" : map.MapReference(field.Name)
                    : map.MapReference(field.Name);
            domains[key] = field.Domain;
        }

        return domains;
    }

    internal static MetadataV2Subtypes? RemapSubtypes(MetadataV2Subtypes? subtypes, GeoservicesImportColumnMap map)
    {
        if (subtypes is null)
        {
            return null;
        }

        return subtypes with
        {
            SubtypeField = map.MapReference(subtypes.SubtypeField),
            Subtypes = subtypes.Subtypes
                .Select(subtype => subtype with
                {
                    FieldOverrides = RemapOverrides(subtype.FieldOverrides, map)
                })
                .ToArray()
        };
    }

    internal static IReadOnlyList<MetadataV2AttributeRule>? RemapAttributeRules(
        IReadOnlyList<MetadataV2AttributeRule>? rules,
        GeoservicesImportColumnMap map)
    {
        if (rules is null)
        {
            return null;
        }

        return rules
            .Select(rule => rule with
            {
                FieldName = string.IsNullOrWhiteSpace(rule.FieldName)
                    ? rule.FieldName
                    : map.MapReference(rule.FieldName),
                ScriptExpression = RemapFeatureReferences(rule.ScriptExpression, map)
            })
            .ToArray();
    }

    internal static string RemapFeatureReferences(string? expression, GeoservicesImportColumnMap map)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return expression ?? string.Empty;
        }

        var rewritten = new StringBuilder(expression.Length);
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (c is '\'' or '"')
            {
                var end = ClosingQuote(expression, i);
                if (end < 0)
                {
                    rewritten.Append(expression.AsSpan(i));
                    break;
                }

                rewritten.Append(expression.AsSpan(i, end - i + 1));
                i = end;
                continue;
            }

            if (TryReadFeatureReference(expression, i, out var fieldName, out var endIndex))
            {
                var mapped = map.MapReference(fieldName);
                if (string.Equals(mapped, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    rewritten.Append(expression.AsSpan(i, endIndex - i));
                }
                else
                {
                    rewritten.Append(FormatFeatureReference(mapped));
                }

                i = endIndex - 1;
                continue;
            }

            rewritten.Append(c);
        }

        return rewritten.ToString();
    }

    private static int ClosingQuote(string text, int open)
    {
        var quote = text[open];
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == quote)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryReadFeatureReference(string text, int start, out string fieldName, out int end)
    {
        fieldName = string.Empty;
        end = start;
        const string token = "$feature";
        if (start + token.Length > text.Length
            || !text.AsSpan(start, token.Length).Equals(token, StringComparison.Ordinal))
        {
            return false;
        }

        if (start > 0)
        {
            var previous = text[start - 1];
            if (char.IsLetterOrDigit(previous) || previous is '_' or '$')
            {
                return false;
            }
        }

        var i = start + token.Length;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length)
        {
            return false;
        }

        if (text[i] == '.')
        {
            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var dotStart = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            if (i == dotStart)
            {
                return false;
            }

            fieldName = text[dotStart..i];
            end = i;
            return true;
        }

        if (text[i] != '[')
        {
            return false;
        }

        i++;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length || text[i] is not ('\'' or '"'))
        {
            return false;
        }

        var quote = text[i];
        var nameStart = ++i;
        while (i < text.Length && text[i] != quote)
        {
            if (text[i] == '\\')
            {
                return false;
            }

            i++;
        }

        if (i >= text.Length)
        {
            return false;
        }

        fieldName = text[nameStart..i];
        i++;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length || text[i] != ']')
        {
            return false;
        }

        end = i + 1;
        return true;
    }

    private static string FormatFeatureReference(string column)
    {
        if (column.Length > 0
            && (char.IsLetter(column[0]) || column[0] == '_')
            && column.All(static c => char.IsLetterOrDigit(c) || c == '_'))
        {
            return "$feature." + column;
        }

        return "$feature[\"" + column.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"]";
    }

    private static Dictionary<string, MetadataV2SubtypeFieldOverride> RemapOverrides(
        IReadOnlyDictionary<string, MetadataV2SubtypeFieldOverride> overrides,
        GeoservicesImportColumnMap map)
    {
        var remapped = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in overrides)
        {
            remapped[map.MapReference(pair.Key)] = pair.Value;
        }

        return remapped;
    }

    private static string Disambiguate(string sanitized, HashSet<string> used)
    {
        var first = Fit(sanitized, "_src");
        if (!used.Contains(first))
        {
            return first;
        }

        for (var suffix = 2; suffix < 10_000; suffix++)
        {
            var candidate = Fit(sanitized, "_src" + suffix.ToString(CultureInfo.InvariantCulture));
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            "Could not allocate a unique import column name for '" + sanitized + "'.");
    }

    private static string Fit(string stem, string suffix)
    {
        var maxStem = MaxIdentifierLength - suffix.Length;
        if (maxStem < 1)
        {
            maxStem = 1;
        }

        if (stem.Length > maxStem)
        {
            stem = stem[..maxStem];
        }

        return stem + suffix;
    }
}

internal sealed record GeoservicesEditorTrackingResolution(
    LayerEditorTracking? Tracking,
    string[] MissingFields)
{
    internal static readonly GeoservicesEditorTrackingResolution Empty = new(null, []);
}

internal sealed record GeoservicesImportColumn(
    GeoservicesFieldInfo Field,
    string SanitizedName,
    string ColumnName,
    bool Renamed);

internal sealed record GeoservicesImportColumnMap(
    IReadOnlyList<GeoservicesImportColumn> Columns,
    bool Spatial)
{
    internal string? ObjectIdFieldName { get; init; }

    internal IReadOnlyList<string> GeometryFieldNames { get; init; } = [];

    internal string MapReference(string? sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            return sourceName ?? string.Empty;
        }

        foreach (var column in Columns)
        {
            if (column.Field.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase))
            {
                return column.ColumnName;
            }
        }

        if (ObjectIdFieldName is not null
            && ObjectIdFieldName.Equals(sourceName, StringComparison.OrdinalIgnoreCase))
        {
            return "objectid";
        }

        if (Spatial && GeometryFieldNames.Any(name => name.Equals(sourceName, StringComparison.OrdinalIgnoreCase)))
        {
            return "geom";
        }

        var sanitized = sourceName.SanitizeFieldName();
        if (string.Equals(sanitized, "objectid", StringComparison.Ordinal))
        {
            return "objectid";
        }

        if (Spatial && string.Equals(sanitized, "geom", StringComparison.Ordinal))
        {
            return "geom";
        }

        return sanitized;
    }
}
