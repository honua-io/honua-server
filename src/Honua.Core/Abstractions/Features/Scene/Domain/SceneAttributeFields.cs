// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Scene.Domain;

public static class SceneAttributeFields
{
    public static bool IsSceneAttribute(this MetadataV2Field field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return !field.Hidden && field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.String;
    }

    // Extrusion and symbology settings may name a field in another letter case than the column has; an exact
    // match wins when two attributes differ only by case.
    public static object? FindAttribute(this IReadOnlyDictionary<string, object?> attributes, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return attributes.TryGetValue(fieldName, out var value)
            ? value
            : attributes.FirstOrDefault(pair => string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
