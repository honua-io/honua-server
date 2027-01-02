// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataAggregationHandler
{
    private static object[] WithDeclaredTypes(
        object[] rows,
        (ParsedAggregation Terminal, MetadataV2Object Resource) source)
    {
        var resultTypes = ResultTypes(source.Terminal, source.Resource);
        return [.. rows.Cast<Dictionary<string, object?>>().Select(row => row.ToDictionary(
            static property => property.Key,
            property => ReadAsDeclared(resultTypes, property),
            row.Comparer))];
    }

    private static object? ReadAsDeclared(
        Dictionary<string, MetadataV2FieldType> resultTypes,
        KeyValuePair<string, object?> property)
        => property.Value is { } value && resultTypes.TryGetValue(property.Key, out var type)
            ? ODataDynamicPropertyTypes.ReadDeclaredValue(type, value) ?? value
            : property.Value;

    // Grouping keys, min and max keep the type of their field; the other aggregates have a type of their own.
    private static Dictionary<string, MetadataV2FieldType> ResultTypes(ParsedAggregation terminal, MetadataV2Object resource)
    {
        var types = new Dictionary<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
        if (terminal.Type is AggregationType.Filter or AggregationType.Compute)
        {
            foreach (var field in resource.VisibleSchemaFields())
            {
                types[field.Name] = field.Type;
            }

            return types;
        }

        var extrema = (terminal.Aggregates ?? [])
            .Where(static aggregate => aggregate.Function is "min" or "max")
            .Select(static aggregate => (Name: aggregate.Alias, aggregate.Field));
        foreach (var (name, field) in (terminal.GroupByFields ?? []).Select(static field => (Name: field, Field: field)).Concat(extrema))
        {
            if (resource.FindVisibleSchemaField(field) is { } schemaField)
            {
                types[name] = schemaField.Type;
            }
        }

        return types;
    }
}
