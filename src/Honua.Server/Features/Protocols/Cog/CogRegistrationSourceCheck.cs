// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Server.Features.Protocols.Cog;

// Reads the COG header at registration so a source that can never be served directly (wrong CRS,
// off the WebMercatorQuad grid, untiled, unsupported codec, unparseable header) is refused with its
// reason instead of registering and then failing every tile. A source the object store cannot
// deliver yet is registered unscanned; the refresh endpoint and the tile path report that failure.
internal sealed class CogRegistrationSourceCheck(
    IEnumerable<ICloudRangeReader> rangeReaders,
    ICogMetadataReader metadataReader,
    ILogger<CogRegistrationSourceCheck> logger)
{
    public async Task<CogSupportEvaluation?> FindUnservableSourceAsync(
        CogRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        var evaluation = await EvaluateSourceAsync(request, cancellationToken).ConfigureAwait(false);
        if (evaluation is null || evaluation.IsSupported)
        {
            return null;
        }

        CogLog.RegistrationRefused(logger, request.LayerId, evaluation.Code);
        return evaluation;
    }

    private async Task<CogSupportEvaluation?> EvaluateSourceAsync(
        CogRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        var reader = rangeReaders.FirstOrDefault(candidate => candidate.Provider == request.Provider);
        if (reader is null)
        {
            return null;
        }

        try
        {
            var metadata = await ReadMetadataAsync(reader, request, cancellationToken).ConfigureAwait(false);
            return metadata is null ? null : CogSupportMatrix.EvaluateSource(metadata);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            CogLog.RegistrationSourceUnreadable(logger, ex, request.LayerId);
            return CogSupportMatrix.InvalidSource;
        }
        // Intentional catch-all: an object the store cannot deliver keeps the unscanned registration path.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CogLog.RegistrationSourceUnreadable(logger, ex, request.LayerId);
            return null;
        }
    }

    private async Task<CogMetadata?> ReadMetadataAsync(
        ICloudRangeReader reader,
        CogRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        var objectMetadata = await reader.GetObjectMetadataAsync(request.Bucket, request.ObjectKey, cancellationToken)
            .ConfigureAwait(false);
        if (objectMetadata.SizeBytes <= 0 || string.IsNullOrWhiteSpace(objectMetadata.ETag))
        {
            return null;
        }

        return await metadataReader.ReadMetadataAsync(
            new CogPinnedRangeReader(reader, objectMetadata.ETag),
            request.Bucket,
            request.ObjectKey,
            cancellationToken).ConfigureAwait(false);
    }
}
