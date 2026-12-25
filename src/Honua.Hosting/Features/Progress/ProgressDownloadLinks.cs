// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Progress;

// A presigned link dies with the credentials that signed it (task-role credentials rotate within
// hours), so a completed job keeps only its artifact id and each authorized status read signs a
// fresh link.
internal static class ProgressDownloadLinks
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public static IOperationProgress WithoutDirectLinks(IOperationProgress progress) => progress switch
    {
        ExportProgress export => export with { DownloadUrl = null },
        PrintProgress print => print with { DownloadUrl = null },
        TileOperationProgress tiles => tiles with
        {
            DownloadUrl = null,
            PublishedArtifact = WithoutDirectLink(tiles.PublishedArtifact),
        },
        _ => progress,
    };

    // The range proxy applies the caller's own read access, so its link stays.
    private static PMTilesArtifactDescriptor? WithoutDirectLink(PMTilesArtifactDescriptor? published)
        => published is null or { UrlStrategy: PMTilesUrlStrategy.RangeProxy }
            ? published
            : published with { AccessUrl = null, AccessUrlExpiresAt = null };

    public static async Task<TProgress> SignAsync<TProgress>(
        ProgressLinkSigner? signer,
        TProgress progress,
        CancellationToken cancellationToken)
        where TProgress : IOperationProgress
    {
        if (signer is null || progress.Status != OperationStatus.Completed)
        {
            return progress;
        }

        var storage = signer.Storage;

        IOperationProgress signed = progress switch
        {
            ExportProgress { ArtifactFileId: { } fileId } export => export with
            {
                DownloadUrl = await storage.GetPresignedUrlAsync(fileId, Lifetime, cancellationToken).ConfigureAwait(false)
            },
            TileOperationProgress tiles => await SignTileLinksAsync(signer, tiles, cancellationToken).ConfigureAwait(false),
            _ => progress
        };
        return (TProgress)signed;
    }

    private static async Task<TileOperationProgress> SignTileLinksAsync(
        ProgressLinkSigner signer,
        TileOperationProgress tiles,
        CancellationToken cancellationToken)
    {
        var storage = signer.Storage;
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
                    AccessUrl = await storage.GetPresignedUrlAsync(published.ArtifactId, signer.PublishedArchiveLifetime, cancellationToken)
                        .ConfigureAwait(false),
                    AccessUrlExpiresAt = DateTimeOffset.UtcNow.Add(signer.PublishedArchiveLifetime)
                }
            };
        }

        return tiles;
    }
}

internal sealed record ProgressLinkSigner(ICloudFileStorage Storage, TimeSpan PublishedArchiveLifetime)
{
    public static ProgressLinkSigner? From(IServiceProvider services)
    {
        if (services.GetService<ICloudFileStorage>() is not { } storage)
        {
            return null;
        }

        var configured = services.GetService<IOptions<CloudStorageOptions>>()?.Value.PMTilesPublish?.SignedUrlLifetime;
        return new(storage, configured is { } lifetime && lifetime > TimeSpan.Zero ? lifetime : new PMTilesPublishOptions().SignedUrlLifetime);
    }
}
