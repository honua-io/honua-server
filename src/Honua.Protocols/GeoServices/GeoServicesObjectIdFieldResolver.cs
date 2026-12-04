// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesObjectIdFieldResolver
{
    // A nonnumeric primary key may use a numeric objectid surrogate, but never an unrelated id or fid attribute.
    public static string ResolveObjectIdFieldName(MetadataV2Object resource)
        => ResolveObjectIdField(resource)?.Name ?? FieldNames.ObjectId;

    public static MetadataV2Field? ResolveObjectIdField(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var primary = resource.SchemaFields.FirstOrDefault(field =>
            field.SemanticRoles.Any(role => role.Equals("id.primary", StringComparison.OrdinalIgnoreCase)));
        if (primary is not null && IsObjectIdCompatible(primary))
        {
            return primary;
        }

        var surrogate = FindNumericV2Field(resource, FieldNames.ObjectId);
        if (primary is not null)
        {
            return surrogate;
        }

        return surrogate ?? FindNumericV2Field(resource, "id") ?? FindNumericV2Field(resource, "fid");
    }

    // Edited rows live in the managed feature store, whose key is the declared integer primary id.
    // Only another object id field is an attribute that has to be matched beside that key.
    public static MetadataV2Field? ResolveObjectIdAttributeBesideKey(MetadataV2Object resource)
        => ResolveObjectIdField(resource) is { } field
           && !field.Name.Equals(resource.FindDeclaredIntegerPrimaryIdField()?.Name, StringComparison.OrdinalIgnoreCase)
            ? field
            : null;

    private static MetadataV2Field? FindNumericV2Field(MetadataV2Object resource, string fieldName)
        => resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase) &&
            IsObjectIdCompatible(field));

    private static bool IsObjectIdCompatible(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    public static long ResolveObjectIdValue(Feature feature, string objectIdFieldName)
        => GeoParquetFeatureWriter.ResolveObjectIdValue(feature, objectIdFieldName);
}
