// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Metadata.Domain.V2;

// The field that identifies a layer's features to map and feature services.
// A nonnumeric primary key may use a numeric objectid surrogate, but never an unrelated id or fid attribute.
public static class MetadataV2ObjectIdField
{
    public static string ResolveName(MetadataV2Object resource)
        => Resolve(resource)?.Name ?? FieldNames.ObjectId;

    public static MetadataV2Field? Resolve(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var primary = resource.SchemaFields.FirstOrDefault(field =>
            field.SemanticRoles.Any(role => role.Equals("id.primary", StringComparison.OrdinalIgnoreCase)));
        if (primary is not null && IsObjectIdCompatible(primary))
        {
            return primary;
        }

        var surrogate = FindNumericField(resource, FieldNames.ObjectId);
        if (primary is not null)
        {
            return surrogate;
        }

        return surrogate ?? FindNumericField(resource, "id") ?? FindNumericField(resource, "fid");
    }

    private static MetadataV2Field? FindNumericField(MetadataV2Object resource, string fieldName)
        => resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase) &&
            IsObjectIdCompatible(field));

    private static bool IsObjectIdCompatible(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;
}
