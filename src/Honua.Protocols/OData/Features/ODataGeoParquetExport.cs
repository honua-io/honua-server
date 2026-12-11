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
        GeoParquetPage page, ODataGeoParquetStreamOptions options, CancellationToken cancellationToken = default)
    {
        var (payload, contentType) = await FormatPageStreamAsync(page, options, cancellationToken).ConfigureAwait(false);
        await using (payload.ConfigureAwait(false))
        using (var copy = new MemoryStream())
        {
            await payload.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            return (copy.ToArray(), contentType);
        }
    }

    internal static Task<(Stream Payload, string ContentType)> FormatPageStreamAsync(
        GeoParquetPage page, ODataGeoParquetStreamOptions options, CancellationToken cancellationToken = default)
    {
        var resource = page.Resource;
        return GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(page, new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = resource.FindPrimaryIdField()?.Name ?? FieldNames.ObjectId,
            ReturnGeometry = true,
            OutputSrid = options.OutputSrid ?? resource.ReadSrid() ?? 4326,
            ReturnZ = true,
            ReturnM = false,
            GeometryLimits = options.GeometryLimits,
            OutFields = options.OutFields,
            Logger = options.Logger,
            EncodingLimits = options.EncodingLimits
        }, cancellationToken);
    }
}
