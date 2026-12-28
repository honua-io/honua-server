// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Geoprocessing;

internal sealed class StagedRasterSourceResult
{
    public required RasterSourceDescriptor Descriptor { get; init; }
    public string? StagedInputObjectKey { get; init; }
    public StagedArtifactClaim? Claim { get; init; }
    public bool SecondBandIsAlpha { get; init; }
    public bool FourthBandIsAlpha { get; init; }
}

internal sealed class StagedUploadStageRequest
{
    public required string OperationId { get; init; }
    public required StagedRasterImportSubmitRequest Submit { get; init; }
    public required IStagedArtifactLeases Leases { get; init; }
    public required IGeoprocessingOutputObjectStore OutputStore { get; init; }
    public required GeoprocessingOutputStagingOptions StagingOptions { get; init; }
    public required IReadOnlyList<ICloudRangeReader> CloudRangeReaders { get; init; }
    public TimeSpan MaxUploadLeaseDuration { get; init; } = TimeSpan.FromMinutes(30);
}

internal static partial class StagedRasterImportStagingHelper
{
    private const int HeaderCaptureLimit = 64 * 1024;

    public static async Task<StagedRasterSourceResult> StageFromUploadAsync(
        StagedUploadStageRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Submit.CallerOwner))
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.Forbidden,
                "A staged upload can be used only by an identified caller.");
        }

        var claim = new StagedArtifactClaim(
            request.Submit.StagedReference!,
            request.Submit.CallerOwner,
            $"raster-ingest:{request.OperationId}");
        var artifact = await ClaimUploadAsync(request, claim, cancellationToken).ConfigureAwait(false);
        var format = ResolveFormat(artifact.FileName);
        var objectKey = GeoprocessingOutputObjectKeys.Build(
            request.StagingOptions.KeyPrefix, request.OperationId, 1, "input", SanitizeFileName(artifact.FileName, format));

        try
        {
            return await StreamAndProbeStagedUploadAsync(request, (claim, artifact, format, objectKey), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await SafeDeleteStagingObjectAsync(request.OutputStore, objectKey).ConfigureAwait(false);
            await SafeReleaseLeaseAsync(request.Leases, claim).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<StagedRasterSourceResult> StreamAndProbeStagedUploadAsync(
        StagedUploadStageRequest request,
        (StagedArtifactClaim Claim, StagedArtifact Artifact, SupportedRasterFormat Format, string ObjectKey) target,
        CancellationToken cancellationToken)
    {
        var mediaType = MediaTypeFor(target.Format);
        byte[] headerPrefix;
        RasterContentIdentity written;
        await using (var sourceStream = await OpenUploadStreamAsync(request.Leases, target.Claim, cancellationToken).ConfigureAwait(false))
        await using (var inspector = new HeaderCapturingStream(sourceStream, HeaderCaptureLimit))
        {
            written = await request.OutputStore
                .WriteAsync(target.ObjectKey, inspector, mediaType, cancellationToken)
                .ConfigureAwait(false);
            headerPrefix = inspector.GetCapturedHeader();
        }

        ValidateFormatHeader(headerPrefix, target.Format, target.Artifact.FileName);
        var (dimensions, pixelScale) = await ProbeDimensionsAsync(request, (target.ObjectKey, target.Format, headerPrefix), cancellationToken)
            .ConfigureAwait(false);
        ValidateDecodedFootprint(dimensions);

        var (secondAlpha, fourthAlpha) = DetectAlphaFromHeader(headerPrefix, target.Format);
        var descriptor = BuildStagedDescriptor(request, (target.Artifact, target.ObjectKey, written), (dimensions, pixelScale));
        return new StagedRasterSourceResult
        {
            Descriptor = descriptor,
            StagedInputObjectKey = target.ObjectKey,
            Claim = target.Claim,
            SecondBandIsAlpha = secondAlpha,
            FourthBandIsAlpha = fourthAlpha,
        };
    }

    private static StagedArtifactRasterSourceDescriptor BuildStagedDescriptor(
        StagedUploadStageRequest request,
        (StagedArtifact Artifact, string ObjectKey, RasterContentIdentity Written) staged,
        (RasterSourceDimensions Dimensions, RasterSourcePixelScale? PixelScale) probed) => new()
        {
            Version = staged.Written.Checksum?.Value ?? staged.Artifact.Reference.Reference,
            ArtifactReference = staged.Artifact.Reference.Reference,
            Provider = request.OutputStore.Provider,
            StoreReference = request.OutputStore.StoreReference,
            ObjectKey = staged.ObjectKey,
            Content = staged.Written,
            DeclaredDimensions = probed.Dimensions,
            DeclaredPixelScale = probed.PixelScale,
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = string.IsNullOrWhiteSpace(request.Submit.TenantId) ? "default" : request.Submit.TenantId,
                AuthorizationSnapshotReference = $"raster-ingest:{request.OperationId}",
            },
        };

    private static async Task<StagedArtifact> ClaimUploadAsync(
        StagedUploadStageRequest request,
        StagedArtifactClaim claim,
        CancellationToken cancellationToken)
    {
        var defaultLease = TimeSpan.FromMinutes(30);
        var duration = request.MaxUploadLeaseDuration > TimeSpan.Zero && request.MaxUploadLeaseDuration < defaultLease
            ? request.MaxUploadLeaseDuration
            : defaultLease;
        try
        {
            return await request.Leases.ClaimAsync(claim, duration, cancellationToken).ConfigureAwait(false);
        }
        catch (StagedUploadException ex)
        {
            throw MapStagedUploadException(ex);
        }
    }

    private static async Task<Stream> OpenUploadStreamAsync(
        IStagedArtifactLeases leases,
        StagedArtifactClaim claim,
        CancellationToken cancellationToken)
    {
        try
        {
            return await leases.OpenReadAsync(claim, cancellationToken).ConfigureAwait(false);
        }
        catch (StagedUploadException ex)
        {
            throw MapStagedUploadException(ex);
        }
    }

    public static StagedRasterImportException MapStagedUploadException(StagedUploadException ex)
    {
        var kind = ex.Failure switch
        {
            StagedUploadFailure.NotFound or StagedUploadFailure.Expired or StagedUploadFailure.ContentLost => StagedRasterImportErrorKind.NotFound,
            StagedUploadFailure.LeaseNotHeld => StagedRasterImportErrorKind.Forbidden,
            StagedUploadFailure.TooLarge or StagedUploadFailure.StagedBytesLimitReached => StagedRasterImportErrorKind.TooLarge,
            StagedUploadFailure.ContentRejected => StagedRasterImportErrorKind.UnsupportedContent,
            StagedUploadFailure.StorageUnavailable or StagedUploadFailure.InsufficientStorage => StagedRasterImportErrorKind.ServiceUnavailable,
            StagedUploadFailure.InvalidState or StagedUploadFailure.Incomplete or StagedUploadFailure.CompletionInProgress => StagedRasterImportErrorKind.Conflict,
            _ => StagedRasterImportErrorKind.InvalidRequest,
        };
        return new StagedRasterImportException(kind, ex.Message, ex);
    }

    public static async Task SafeDeleteStagingObjectAsync(IGeoprocessingOutputObjectStore store, string? objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            return;
        }

        try
        {
            await store.DeleteAsync(objectKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort cleanup; orphan sweeper reclaims any residual staging object.
        }
    }

    public static async Task SafeReleaseLeaseAsync(IStagedArtifactLeases? leases, StagedArtifactClaim? claim)
    {
        if (leases is null || claim is null)
        {
            return;
        }

        try
        {
            await leases.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort cleanup; lease expires naturally if release fails transiently.
        }
    }
}
