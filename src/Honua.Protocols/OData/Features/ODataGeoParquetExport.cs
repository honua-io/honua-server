// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.OData;

internal static class ODataGeoParquetExport
{
    internal static async Task<(ReadOnlyMemory<byte> Payload, string ContentType)> FormatPageAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        GeometryLimits geometryLimits,
        string[]? outFields = null,
        ILogger? logger = null,
        GeoParquetLimits? encodingLimits = null,
        CancellationToken cancellationToken = default)
    {
        var (payload, contentType) = await FormatPageStreamAsync(result, resource, new ODataGeoParquetStreamOptions
        {
            GeometryLimits = geometryLimits,
            OutFields = outFields,
            Logger = logger,
            EncodingLimits = encodingLimits
        }, cancellationToken).ConfigureAwait(false);
        await using (payload.ConfigureAwait(false))
        using (var copy = new MemoryStream())
        {
            await payload.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            return (copy.ToArray(), contentType);
        }
    }

    internal static Task<(Stream Payload, string ContentType)> FormatPageStreamAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        ODataGeoParquetStreamOptions options,
        CancellationToken cancellationToken = default)
    {
        var geometryLimits = options.GeometryLimits;
        var outFields = options.OutFields;
        var logger = options.Logger;
        var encodingLimits = options.EncodingLimits;
        var objectIdFieldName = resource.FindPrimaryIdField()?.Name ?? FieldNames.ObjectId;
        var outputSrid = options.OutputSrid ?? resource.ReadSrid() ?? 4326;
        return GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(result, resource, new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = objectIdFieldName,
            ReturnGeometry = true,
            OutputSrid = outputSrid,
            ReturnZ = true,
            ReturnM = false,
            GeometryLimits = geometryLimits,
            OutFields = outFields,
            Logger = logger,
            EncodingLimits = encodingLimits
        }, cancellationToken);
    }
}
