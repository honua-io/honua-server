// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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
        => ExposedNameOf(field.Name);

    public string ExposedNameOf(string physicalName)
        => _index.PhysicalToExposed.TryGetValue(physicalName, out var exposed) ? exposed : physicalName;

    public string? ExposedIdentifierName(MetadataV2Object resource)
        => resource.FindPrimaryIdField() is { } identifier &&
           _index.PhysicalToExposed.TryGetValue(identifier.Name, out var name) ? name : null;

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

    public bool IncludesComputedField(ImmutableArray<string> physicalNames)
    {
        if (_index.ComputedFields.Count == 0)
        {
            return false;
        }

        foreach (var name in physicalNames)
        {
            if (_index.PhysicalToField.TryGetValue(name, out var field) && IsComputed(field))
            {
                return true;
            }
        }

        return false;
    }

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

    public object? ReadValue(MetadataV2Field field, IReadOnlyDictionary<string, object?> physicalAttributes)
        => IsComputed(field)
            ? EvaluateComputed(field, physicalAttributes)
            : physicalAttributes.GetValueOrDefault(field.Name);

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
        var allowedFields = allowedExposedNames is null
            ? null
            : allowedExposedNames.Select(name => ResolvePhysicalName(name) ?? name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ProjectPreparedProperties(physicalAttributes, physicalAttributes, allowedFields);
    }

    private Dictionary<string, object?> ProjectPreparedProperties(
        IReadOnlyDictionary<string, object?> prepared,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? allowedFields)
    {
        var projected = new Dictionary<string, object?>(prepared.Count, StringComparer.Ordinal);
        foreach (var (key, value) in prepared)
        {
            if (allowedFields is not null && !allowedFields.Contains(key))
            {
                continue;
            }

            if (IsVisibleStoredField(key))
            {
                projected[ExposedNameOf(key)] = value;
            }
        }

        AppendComputedProperties(projected, physicalAttributes, allowedFields);
        return projected;
    }

    // Both the built properties and the projection use physical names. An alias may match another stored field.
    public GeoJsonFeature ApplyTo(
        GeoJsonFeature feature,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? projectedProperties)
        => feature with
        {
            Properties = ProjectPreparedProperties(feature.Properties, physicalAttributes, projectedProperties)
        };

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

    public void AppendComputedProperties(
        Dictionary<string, object?> target,
        IReadOnlyDictionary<string, object?> physicalAttributes,
        IReadOnlySet<string>? projectedFields)
    {
        if (_index.ComputedFields.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, object?>? normalized = null;
        foreach (var field in _index.ComputedFields)
        {
            if (projectedFields is not null && !projectedFields.Contains(field.Name))
            {
                continue;
            }

            normalized ??= NormalizeVisibleAttributes(physicalAttributes);
            var result = AttributeRuleExpression.Evaluate(field.Expression, normalized, expectBoolean: false);
            if (result.Status == AttributeRuleExpressionStatus.Computed)
            {
                target[ExposedNameOf(field)] = result.Value;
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

    private bool IsVisibleStoredField(string key)
        => _index.PhysicalToField.TryGetValue(key, out var field) && !IsComputed(field);

    private Dictionary<string, object?> NormalizeVisibleAttributes(
        IReadOnlyDictionary<string, object?> source)
    {
        var normalized = new Dictionary<string, object?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (!IsVisibleStoredField(key))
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
