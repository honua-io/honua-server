// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesObjectIdFieldResolver
{
    public static string ResolveObjectIdFieldName(MetadataV2Object resource)
        => MetadataV2ObjectIdField.ResolveName(resource);

    public static MetadataV2Field? ResolveObjectIdField(MetadataV2Object resource)
        => MetadataV2ObjectIdField.Resolve(resource);

    public static long ResolveObjectIdValue(Feature feature, string objectIdFieldName)
        => GeoParquetFeatureWriter.ResolveObjectIdValue(feature, objectIdFieldName);
}
