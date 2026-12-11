// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Apache.Arrow;
using Apache.Arrow.Types;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal static class GeoParquetQueryFormatter
{
    public static async Task<(byte[] response, string contentType)> FormatAsGeoParquetAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        string[]? outFields = null,
        ILogger? logger = null,
        GeoParquetLimits? encodingLimits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var (response, contentType) = await GeoParquetFeatureWriter.FormatAsGeoParquetAsync(
            result,
            resource,
            objectIdFieldName,
            returnGeometry,
            outputSrid,
            returnZ,
            returnM,
            geometryLimits,
            outFields,
            logger,
            encodingLimits,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return (response.ToArray(), contentType);
    }

    public static Task<(Stream response, string contentType)> FormatAsGeoParquetStreamAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        GeoParquetStreamEncodingOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(result, resource, options with
        {
            ObjectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource)
        }, cancellationToken);
    }

    internal static List<MetadataV2Field> ResolveSelectedFields(MetadataV2Object resource, string[]? outFields)
    {
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        return GeoParquetFeatureWriter.ResolveSelectedFields(resource, objectIdFieldName, outFields);
    }

    internal static void EnsureSupportedCloudNativeGeometrySrid(bool includeGeometry, int srid, string formatLabel)
        => GeoParquetFeatureWriter.EnsureSupportedCloudNativeGeometrySrid(includeGeometry, srid, formatLabel);

    internal static void EnsureSupportedCloudNativeGeometryMeasures(bool includeGeometry, bool returnM, string formatLabel)
        => GeoParquetFeatureWriter.EnsureSupportedCloudNativeGeometryMeasures(includeGeometry, returnM, formatLabel);

    internal static List<(string name, IArrowType type)> DetectRuntimeFields(
        ImmutableArray<Feature> features,
        MetadataV2Object resource)
        => GeoParquetFeatureWriter.DetectRuntimeFields(features, resource);

    internal static object? GetAttributeValue(Feature feature, string fieldName)
        => GeoParquetFeatureWriter.GetAttributeValue(feature, fieldName);

    internal static byte[]? ProcessGeometry(
        byte[]? geometryBytes,
        int outputSrid,
        GeometryLimits geometryLimits,
        bool returnZ,
        bool returnM,
        long featureId = 0,
        ILogger? logger = null)
        => GeoParquetFeatureWriter.ProcessGeometry(geometryBytes, outputSrid, geometryLimits, returnZ, returnM, featureId, logger);
}
