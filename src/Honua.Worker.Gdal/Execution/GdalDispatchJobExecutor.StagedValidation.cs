// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalDispatchJobExecutor
{
    private sealed class StagedHydrationBudget(long maxTotalBytes)
    {
        private long _declaredBytes;
        private long _hydratedBytes;

        public string? ReserveDeclared(StagedArtifactRasterSourceDescriptor descriptor)
        {
            if (descriptor.Content.SizeBytes > maxTotalBytes)
            {
                return $"Staged raster input '{descriptor.ArtifactReference}' size exceeds configured MaxStagedArtifactBytes={maxTotalBytes.ToString(CultureInfo.InvariantCulture)}.";
            }

            var (nextTotal, failure) = Accumulate(_declaredBytes, descriptor.Content.SizeBytes);
            if (failure is not null)
            {
                return failure;
            }

            _declaredBytes = nextTotal;
            return null;
        }

        public string? RecordHydrated(long bytesRead)
        {
            var (nextTotal, failure) = Accumulate(_hydratedBytes, bytesRead);
            if (failure is not null)
            {
                return failure;
            }

            _hydratedBytes = nextTotal;
            return null;
        }

        private (long NextTotal, string? Failure) Accumulate(long currentTotal, long delta)
        {
            if (delta < 0)
            {
                return (currentTotal, "Staged raster input reported a negative byte size.");
            }

            long nextTotal;
            try
            {
                nextTotal = checked(currentTotal + delta);
            }
            catch (OverflowException)
            {
                return (currentTotal, $"Staged raster inputs exceed configured aggregate MaxStagedArtifactBytes={maxTotalBytes.ToString(CultureInfo.InvariantCulture)}.");
            }

            if (nextTotal > maxTotalBytes)
            {
                return (currentTotal, $"Staged raster inputs total {nextTotal.ToString(CultureInfo.InvariantCulture)} bytes, exceeding configured aggregate MaxStagedArtifactBytes={maxTotalBytes.ToString(CultureInfo.InvariantCulture)}.");
            }

            return (nextTotal, null);
        }
    }

    private sealed class StagedMaterializeRequest
    {
        public required Stream Source { get; init; }

        public required string OutputPath { get; init; }

        public required StagedArtifactRasterSourceDescriptor Descriptor { get; init; }

        public required GdalWorkerOptions Options { get; init; }

        public required StagedHydrationBudget Budget { get; init; }
    }

    private static async Task<string?> MaterializeAndVerifyStagedSourceAsync(
        StagedMaterializeRequest request,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var copyFailure = await CopyBoundedToDiskAsync(request, hash, cancellationToken).ConfigureAwait(false);
        if (copyFailure is not null)
        {
            return copyFailure;
        }

        var expected = request.Descriptor.Content.Checksum;
        var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (expected is null
            || !string.Equals(expected.Algorithm, "sha256", StringComparison.Ordinal)
            || !string.Equals(expected.Value, digest, StringComparison.OrdinalIgnoreCase))
        {
            return $"Staged raster input '{request.Descriptor.ArtifactReference}' failed content-integrity verification.";
        }

        return await ValidateHydratedStagedRasterAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> CopyBoundedToDiskAsync(
        StagedMaterializeRequest request,
        IncrementalHash hash,
        CancellationToken cancellationToken)
    {
        var copied = 0L;
        var declaredSize = request.Descriptor.Content.SizeBytes;
        await using var output = new FileStream(
            request.OutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        while (true)
        {
            var read = await request.Source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            copied = checked(copied + read);
            if (copied > declaredSize || copied > request.Options.MaxStagedArtifactBytes)
            {
                return $"Staged raster input '{request.Descriptor.ArtifactReference}' exceeded its declared size while materializing.";
            }

            var aggregateFailure = request.Budget.RecordHydrated(read);
            if (aggregateFailure is not null)
            {
                return aggregateFailure;
            }

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return copied == declaredSize
            ? null
            : $"Staged raster input '{request.Descriptor.ArtifactReference}' did not match its declared size.";
    }

    private static async Task<string?> ValidateHydratedStagedRasterAsync(
        StagedMaterializeRequest request,
        CancellationToken cancellationToken)
    {
        var untrustedReason = await GdalUntrustedFileScanner
            .ScanFileAsync(request.OutputPath, cancellationToken)
            .ConfigureAwait(false);
        if (untrustedReason is not null)
        {
            TryDeleteHydratedFile(request.OutputPath);
            return $"Staged raster input '{request.Descriptor.ArtifactReference}' rejected: {untrustedReason}";
        }

        var admission = GdalRasterFileHeaderGuard.AdmitStagedFile(
            new StagedHeaderCheckRequest
            {
                FilePath = request.OutputPath,
                DeclaredDimensions = request.Descriptor.DeclaredDimensions,
                Options = request.Options,
            });
        if (!admission.IsAdmitted)
        {
            TryDeleteHydratedFile(request.OutputPath);
            return $"Staged raster input '{request.Descriptor.ArtifactReference}' failed header verification: {admission.Error}";
        }

        return null;
    }

    private static void TryDeleteHydratedFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Workspace cleanup in finally removes any leftover scratch files.
        }
    }
}
