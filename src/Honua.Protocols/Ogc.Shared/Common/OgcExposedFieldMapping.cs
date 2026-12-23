// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.Ogc.Common;

internal sealed class OgcExposedFieldMapping
{
    private sealed class FieldIndex
    {
        public required Dictionary<string, string> PhysicalToExposed { get; init; }
        public required Dictionary<string, MetadataV2Field> ExposedToField { get; init; }
        public required Dictionary<string, MetadataV2Field> PhysicalToField { get; init; }
        public required List<MetadataV2Field> ComputedFields { get; init; }
    }

    private readonly FieldIndex _index;

    private OgcExposedFieldMapping(FieldIndex index)
    {
        _index = index;
        HasAliases = index.PhysicalToExposed.Any(static pair => !string.Equals(pair.Key, pair.Value, StringComparison.Ordinal));
        HasAliasesOrComputed = HasAliases || index.ComputedFields.Count > 0;
    }

    public bool HasAliases { get; }

    public bool HasAliasesOrComputed { get; }

    public IReadOnlyList<MetadataV2Field> ComputedFields => _index.ComputedFields;

    public IEnumerable<(MetadataV2Field Field, string ExposedName)> ExposedEntries
        => _index.PhysicalToField.Select(pair => (pair.Value, _index.PhysicalToExposed[pair.Key]));

    public static OgcExposedFieldMapping For(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, string>? publicationAliases = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var physicalToExposed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exposedToField = new Dictionary<string, MetadataV2Field>(StringComparer.OrdinalIgnoreCase);
        var physicalToField = new Dictionary<string, MetadataV2Field>(StringComparer.OrdinalIgnoreCase);
        var computed = new List<MetadataV2Field>();

        foreach (var field in resource.SchemaFields)
        {
            if (field.Hidden || string.IsNullOrWhiteSpace(field.Name))
            {
                continue;
            }

            var exposedName = ResolveExposedName(field, publicationAliases);
            physicalToExposed[field.Name] = exposedName;
            physicalToField[field.Name] = field;
            exposedToField.TryAdd(exposedName, field);
            if (IsComputed(field))
            {
                computed.Add(field);
            }
        }

        return new OgcExposedFieldMapping(new FieldIndex
        {
            PhysicalToExposed = physicalToExposed,
            ExposedToField = exposedToField,
            PhysicalToField = physicalToField,
            ComputedFields = computed
        });
    }

    public static bool IsComputed(MetadataV2Field field) => !string.IsNullOrWhiteSpace(field.Expression);

    public string ExposedNameOf(MetadataV2Field field)
        => _index.PhysicalToExposed.TryGetValue(field.Name, out var exposed) ? exposed : field.Name;

    public string? ExposedGeometryName(MetadataV2Object resource, string? fallback)
    {
        var geometryField = resource.FindPrimaryGeometryField();
        return geometryField is not null ? ExposedNameOf(geometryField) : fallback;
    }

    public string? ResolvePhysicalName(string requestedName)
    {
        var trimmed = requestedName.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (_index.ExposedToField.TryGetValue(trimmed, out var byExposed))
        {
            return byExposed.Name;
        }

        return _index.PhysicalToField.TryGetValue(trimmed, out var byPhysical) ? byPhysical.Name : null;
    }

    public MetadataV2Field? FindField(string requestedName)
    {
        var trimmed = requestedName.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (_index.ExposedToField.TryGetValue(trimmed, out var byExposed))
        {
            return byExposed;
        }

        return _index.PhysicalToField.TryGetValue(trimmed, out var byPhysical) ? byPhysical : null;
    }

    public bool IsComputedName(string requestedName)
        => FindField(requestedName) is { } field && IsComputed(field);

    public string? FindComputedFieldInFilter(FilterExpression expression)
    {
        if (_index.ComputedFields.Count == 0)
        {
            return null;
        }

        string? matched = null;
        FilterExpressionHelpers.RewriteProperties(
            expression,
            property =>
            {
                if (matched is null && IsComputedName(property.PropertyName))
                {
                    matched = property.PropertyName;
                }

                return property;
            });
        return matched;
    }

    public object? EvaluateComputed(MetadataV2Field field, IReadOnlyDictionary<string, object?> physicalAttributes)
    {
        if (!IsComputed(field) || !_index.PhysicalToField.ContainsKey(field.Name))
        {
            return null;
        }

        var normalized = NormalizeVisibleAttributes(physicalAttributes);
        var result = AttributeRuleExpression.Evaluate(field.Expression, normalized, expectBoolean: false);
        return result.Status == AttributeRuleExpressionStatus.Computed ? result.Value : null;
    }

    public Dictionary<string, object?> ProjectProperties(
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? allowedExposedNames = null)
    {
        var projected = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in physicalAttributes)
        {
            if (!_index.PhysicalToField.TryGetValue(key, out var field) || IsComputed(field))
            {
                continue;
            }

            var targetName = _index.PhysicalToExposed.TryGetValue(key, out var exposed) ? exposed : key;
            if (allowedExposedNames is null || allowedExposedNames.Contains(targetName) || allowedExposedNames.Contains(key))
            {
                projected[targetName] = value;
            }
        }

        AppendComputedProperties(projected, physicalAttributes, allowedExposedNames);
        return projected;
    }

    // Renames a built GeoJSON feature's properties to their exposed names and adds the computed ones.
    public GeoJsonFeature ApplyTo(
        GeoJsonFeature feature,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? projectedProperties)
    {
        var exposedProperties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in feature.Properties)
        {
            // Keys are physical names. An alias that equals another field's physical name must not redirect them.
            var targetName = _index.PhysicalToExposed.GetValueOrDefault(key, key);
            if (projectedProperties is null || projectedProperties.Contains(key) || projectedProperties.Contains(targetName))
            {
                exposedProperties[targetName] = value;
            }
        }

        var computed = ProjectProperties(physicalAttributes, projectedProperties);
        foreach (var computedField in _index.ComputedFields)
        {
            var exposedName = ExposedNameOf(computedField);
            if (computed.TryGetValue(exposedName, out var computedValue))
            {
                exposedProperties[exposedName] = computedValue;
            }
        }

        return feature with { Properties = exposedProperties };
    }

    public FilterExpression RewriteFilter(FilterExpression expression)
    {
        if (!HasAliases)
        {
            return expression;
        }

        return FilterExpressionHelpers.RewriteProperties(
            expression,
            property => new PropertyReference(ResolvePhysicalName(property.PropertyName) ?? property.PropertyName));
    }

    private void AppendComputedProperties(
        Dictionary<string, object?> target,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? allowedExposedNames)
    {
        if (_index.ComputedFields.Count == 0)
        {
            return;
        }

        var normalized = NormalizeVisibleAttributes(physicalAttributes);
        foreach (var field in _index.ComputedFields)
        {
            var exposedName = ExposedNameOf(field);
            if (allowedExposedNames is not null &&
                !allowedExposedNames.Contains(exposedName) &&
                !allowedExposedNames.Contains(field.Name))
            {
                continue;
            }

            var result = AttributeRuleExpression.Evaluate(field.Expression, normalized, expectBoolean: false);
            if (result.Status == AttributeRuleExpressionStatus.Computed)
            {
                target[exposedName] = result.Value;
            }
        }
    }

    private static string ResolveExposedName(
        MetadataV2Field field,
        IReadOnlyDictionary<string, string>? publicationAliases)
    {
        if (publicationAliases is not null)
        {
            foreach (var (key, value) in publicationAliases)
            {
                if (string.Equals(key, field.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return field.Name;
    }

    private Dictionary<string, object?> NormalizeVisibleAttributes(
        IReadOnlyDictionary<string, object?> source)
    {
        var normalized = new Dictionary<string, object?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (!_index.PhysicalToField.ContainsKey(key))
            {
                continue;
            }

            normalized[key] = UnwrapJsonElement(value);
        }

        return normalized;
    }

    private static object? UnwrapJsonElement(object? value)
    {
        if (value is not JsonElement element)
        {
            return value;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var intVal) => intVal,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value
        };
    }
}
