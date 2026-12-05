// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles.PMTiles;

namespace Honua.Infrastructure.Progress;

// A presigned link dies with the credentials that signed it (task-role credentials rotate within
// hours), so a completed job keeps only its artifact id and each authorized status read signs a
// fresh link.
internal static class ProgressDownloadLinks
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public static async Task<TProgress> SignAsync<TProgress>(
        ICloudFileStorage? storage,
        TProgress progress,
        CancellationToken cancellationToken)
        where TProgress : IOperationProgress
    {
        if (storage is null || progress.Status != OperationStatus.Completed)
        {
            return progress;
        }

        IOperationProgress signed = progress switch
        {
            ExportProgress { ArtifactFileId: { } fileId } export => export with
            {
                DownloadUrl = await storage.GetPresignedUrlAsync(fileId, Lifetime, cancellationToken).ConfigureAwait(false)
            },
            TileOperationProgress tiles => await SignTileLinksAsync(storage, tiles, cancellationToken).ConfigureAwait(false),
            _ => progress
        };
        return (TProgress)signed;
    }

    private static async Task<TileOperationProgress> SignTileLinksAsync(
        ICloudFileStorage storage,
        TileOperationProgress tiles,
        CancellationToken cancellationToken)
    {
        if (tiles.ArchiveFileId is { } archiveFileId)
        {
            tiles = tiles with
            {
                DownloadUrl = await storage.GetPresignedUrlAsync(archiveFileId, Lifetime, cancellationToken).ConfigureAwait(false)
            };
        }

        if (tiles.PublishedArtifact is { UrlStrategy: PMTilesUrlStrategy.SignedUrl } published)
        {
            tiles = tiles with
            {
                PublishedArtifact = published with
                {
                    AccessUrl = await storage.GetPresignedUrlAsync(published.ArtifactId, Lifetime, cancellationToken).ConfigureAwait(false),
                    AccessUrlExpiresAt = DateTimeOffset.UtcNow.Add(Lifetime)
                }
            };
        }

        return tiles;
    }
}
