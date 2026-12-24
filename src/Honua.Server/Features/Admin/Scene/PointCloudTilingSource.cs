// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Honua.Infrastructure.Scene;
using Honua.Scene;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Server.Features.Admin.ScenePointCloudIngestEndpoints;

namespace Honua.Server.Features.Admin.Scene;

// The managed reader cannot tile a compressed (LAZ/COPC) buffer or a projected source CRS, so the
// out-of-tree pcloud.translate worker turns those into uncompressed, geographic (EPSG:4979) LAS first.
// Without a registered decompressor the managed reader rejects them with the documented 400.
internal sealed class PointCloudTilingSource(SceneIngestSource upload, ClaimsPrincipal user, string? sourceEpsg)
{
    public const string DecompressionErrorCode = "PCLOUD_DECOMPRESS";

    public async Task<PointCloudSceneIngestRequest> ReadInJobAsync(
        IServiceProvider services, PointCloudSceneIngestRequest request, CancellationToken cancellationToken)
    {
        var budget = services.GetRequiredService<SceneJobBudget>();
        var document = await upload.ReadInJobAsync(budget, cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrepareAsync(services, request with { Source = document }, cancellationToken).ConfigureAwait(false);
        }
        catch (PointCloudDecompressionException exception)
        {
            throw new ValidationException($"{DecompressionErrorCode}: Point-cloud decompression failed: {exception.Message}");
        }
    }

    public async Task<PointCloudSceneIngestRequest> PrepareAsync(
        IServiceProvider services, PointCloudSceneIngestRequest request, CancellationToken cancellationToken)
    {
        var budget = services.GetRequiredService<SceneJobBudget>();
        var isCompressed = PointCloudCompressionDetector.IsCompressed(request.Source);
        if ((isCompressed || sourceEpsg is not null) && services.GetService<IPointCloudDecompressorFactory>() is { } factory)
        {
            EnsureDecompressedSizeFits(budget, request.Source);
            var decompressor = factory.Create(user);
            var logger = services.GetRequiredService<ILogger<ScenePointCloudIngestEndpointsLogCategory>>();
            ScenePointCloudIngestLog.DecompressionDispatched(logger, isCompressed, sourceEpsg ?? "<none>");
            var document = await budget.PrepareAsync(
                token => decompressor.DecompressAsync(request.Source, sourceEpsg, token), cancellationToken).ConfigureAwait(false);

            // The worker's EPSG:4979 output is longitude-first only when it reprojected; otherwise
            // decompression is verbatim and the caller's axis-order hint still applies.
            request = request with
            {
                Source = document,
                SourceCrs = sourceEpsg is null ? request.SourceCrs : PointCloudSourceCrs.GeographicLonLat,
            };
        }

        // Decompression can grow the source far past the size the request declared.
        await budget.RenewAdmittedAsync(
            new SceneJobSource(SceneSourceKind.PointCloud, request.Source.LongLength), cancellationToken).ConfigureAwait(false);
        return request;
    }

    // Decompression can grow the source far past its upload size, so the size the header declares is
    // checked before any worker is asked to produce it.
    private static void EnsureDecompressedSizeFits(SceneJobBudget budget, byte[] document)
    {
        if (LasPublicHeader.TryProjectUncompressedBytes(document, out var projected)
            && projected > (ulong)budget.MaxSourceBytes)
        {
            throw budget.RefuseSource(
                SceneSourceKind.PointCloud, budget.MaxSourceBytes, (long)Math.Min(projected, long.MaxValue));
        }
    }
}
