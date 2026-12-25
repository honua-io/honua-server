// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

internal sealed partial class GeoServerRestClient
{
    private static GeoServerFeatureTypeInfo ParseFeatureType(JsonElement featureType)
    {
        var attributes = EnumerateCollectionItems(featureType, "attributes", "attribute")
            .Where(static attribute => attribute.ValueKind == JsonValueKind.Object)
            .Select(static attribute => (
                Name: GetOptionalStringProperty(attribute, "name") ?? string.Empty,
                Source: GetOptionalStringProperty(attribute, "source")?.Trim().Trim('"'),
                IsGeometry: GetOptionalStringProperty(attribute, "binding")?.Contains(".jts.geom.", StringComparison.Ordinal) == true))
            .ToArray();
        return new GeoServerFeatureTypeInfo
        {
            HasRowFilter = featureType.TryGetProperty("cqlFilter", out var filter) && !SelectsEveryRow(filter),
            IsSqlView = EnumerateCollectionItems(featureType, "metadata", "entry").Any(IsVirtualTable),
            AttributeNames = [.. attributes.Select(static attribute => attribute.Name)],
            GeometryAttributeNames = [.. attributes.Where(static attribute => attribute.IsGeometry).Select(static attribute => attribute.Name)],
            ComputedAttributeNames = [.. attributes
                .Where(static attribute => !string.IsNullOrEmpty(attribute.Source) && attribute.Source != attribute.Name)
                .Select(static attribute => attribute.Name)]
        };
    }

    private static bool SelectsEveryRow(JsonElement filter)
        => filter.ValueKind == JsonValueKind.Null
            || (filter.ValueKind == JsonValueKind.String
                && filter.GetString()!.Trim() is var text
                && (text.Length == 0 || text.Equals("INCLUDE", StringComparison.OrdinalIgnoreCase)));

    private static bool IsVirtualTable(JsonElement entry)
        => entry.ValueKind == JsonValueKind.Object
            && (entry.TryGetProperty("virtualTable", out _)
                || string.Equals(GetOptionalStringProperty(entry, "@key"), "JDBC_VIRTUAL_TABLE", StringComparison.OrdinalIgnoreCase));
}
