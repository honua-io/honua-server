// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Microsoft.Extensions.Logging;

using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal static class MultidimCoverageScanJob
{
    // The process id must match the worker's handled-process id.
    public const string ProcessId = "coverage.multidim.metadata";

    public const string RegistrationIdParam = "honua.coverage.registration_id";

    private const string JobContentType = "application/json";

    public static ExecutionJobSpec BuildSpec(MultidimensionalCoverageRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ProcessId,
            [StepInput("provider")] = registration.Provider.ToString(),
            [StepInput("bucket")] = registration.Bucket,
            [StepInput("objectKey")] = registration.ObjectKey,
            [RegistrationIdParam] = registration.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        return new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = LocalBatchComputeBackend.BackendId,
            WorkloadName = $"coverage-multidim-scan:{registration.Id}",
            // Native profile routes the job to the GDAL worker (NetCDF/HDF5 drivers)
            // via the claim fence and away from the lean managed dispatcher.
            RuntimeProfile = RuntimeProfiles.Native,
            Parameters = parameters,
        };
    }

    public static async Task<string> SubmitAsync(MultidimCoverageScanSubmission submission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var (jobStore, jobQueue, registration) = (submission.JobStore, submission.JobQueue, submission.Registration);

        var jobId = $"covscan-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var record = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Queued",
            Audit = new OperationAuditInfo { TenantId = submission.TenantId },
            Spec = BuildSpec(registration),
        };

        var created = await jobStore.TryCreateAsync(record, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!created)
        {
            throw new InvalidOperationException($"Failed to create coverage scan job '{jobId}'.");
        }

        await jobQueue.EnqueueAsync(jobId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return jobId;
    }

    public static bool IsScanJob(ExecutionJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Spec.Parameters.TryGetValue(
                   ExecutionJobParameterKeys.GeoprocessingProcessDefinitions, out var process) &&
               string.Equals(process, ProcessId, StringComparison.Ordinal);
    }

    public static bool TryGetRegistrationId(ExecutionJobRecord job, out long registrationId)
    {
        ArgumentNullException.ThrowIfNull(job);
        registrationId = 0;
        return job.Spec.Parameters.TryGetValue(RegistrationIdParam, out var raw) &&
               long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out registrationId);
    }

    public static MultidimensionalCoverageMetadata? TryMapArtifact(
        string? artifactReference,
        MultidimensionalCoverageFormat format,
        IReadOnlyList<string> variables)
    {
        if (!TryDecodeDataUri(artifactReference, out var json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("mdiminfo", out var mdim))
            {
                return null;
            }

            var metadata = GdalMultidimensionalMetadataMapper.Map(mdim.GetRawText(), format, variables);

            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                metadata = GdalInfoCoverageEnricher.Enrich(metadata, info.GetRawText());
            }

            // The classic raster view can normalize NetCDF rows to north-up.
            // Explicit coordinate endpoints describe the preserved Zarr row order.
            if (root.TryGetProperty("yAxisAscending", out var ascending) &&
                ascending.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                metadata = metadata with { YAxisAscending = ascending.GetBoolean(), HasYAxisOrientation = true };
            }

            return metadata;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // MultidimensionalCoverageUnsupportedLayoutException et al. — the worker
            // produced output the mapper could not interpret. Treat as no metadata.
            return null;
        }
    }

    public static bool TryGetZarrRootPath(string? artifactReference, out string rootPath)
    {
        rootPath = string.Empty;
        if (!TryDecodeDataUri(artifactReference, out var json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("zarr", out var zarr) &&
                zarr.ValueKind == JsonValueKind.Object &&
                zarr.TryGetProperty("rootPath", out var rp) &&
                rp.ValueKind == JsonValueKind.String)
            {
                var value = rp.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    rootPath = value;
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // fall through
        }

        return false;
    }

    public static async Task RegisterDerivedZarrAsync(
        IZarrStore zarrStore,
        ZarrMetadataExtractor zarrMetadataReader,
        IEnumerable<ICloudRangeReader> rangeReaders,
        MultidimensionalCoverageRegistration registration,
        string zarrRootPath,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(zarrStore);
        ArgumentNullException.ThrowIfNull(registration);

        var existing = await zarrStore.ListByLayerAsync(registration.LayerId, cancellationToken).ConfigureAwait(false);
        var alreadyRegistered = existing.Any(candidate =>
            candidate.Provider == registration.Provider &&
            string.Equals(candidate.Bucket, registration.Bucket, StringComparison.Ordinal) &&
            string.Equals(candidate.RootPath, zarrRootPath, StringComparison.Ordinal));
        if (alreadyRegistered)
        {
            return; // Already registered by an earlier poll.
        }

        var zarr = await zarrStore.RegisterAsync(
            new ZarrRegistrationRequest
            {
                LayerId = registration.LayerId,
                Name = $"{registration.Name} (Zarr)",
                Description = $"Derived from multidimensional coverage {registration.Id}.",
                Provider = registration.Provider,
                Bucket = registration.Bucket,
                RootPath = zarrRootPath,
            },
            cancellationToken).ConfigureAwait(false);

        var rangeReader = rangeReaders?.FirstOrDefault(r => r.Provider == registration.Provider);
        if (rangeReader is null)
        {
            return;
        }

        try
        {
            var metadata = await zarrMetadataReader
                .ReadMetadataAsync(rangeReader, registration.Bucket, zarrRootPath, cancellationToken)
                .ConfigureAwait(false);
            if (registration.Metadata is { } sourceMetadata)
            {
                metadata = EnrichDerivedZarrMetadata(metadata, sourceMetadata);
            }
            await zarrStore.UpdateMetadataAsync(zarr.Id, metadata, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Registration stands; the derived store becomes servable once its
            // metadata is scanned (e.g. via the Zarr admin refresh).
            MultidimensionalCoverageLog.DerivedZarrScanDeferred(logger, zarr.Id, ex.Message);
        }
    }

    // Derived Zarr metadata needs the source georeferencing manifest because conversion preserves array data and row order without that manifest.
    internal static ZarrStoreMetadata EnrichDerivedZarrMetadata(
        ZarrStoreMetadata zarrMetadata,
        MultidimensionalCoverageMetadata sourceMetadata)
    {
        ArgumentNullException.ThrowIfNull(zarrMetadata);
        ArgumentNullException.ThrowIfNull(sourceMetadata);

        var primary = zarrMetadata.Arrays.FirstOrDefault(array =>
            sourceMetadata.Variables.Any(variable =>
                string.Equals(variable.Name, array.Name, StringComparison.OrdinalIgnoreCase)))
            ?? zarrMetadata.Arrays.FirstOrDefault();

        var xDim = zarrMetadata.SpatialXDimension ?? FindDimension(primary, IsXDimension);
        var yDim = zarrMetadata.SpatialYDimension ?? FindDimension(primary, IsYDimension);
        var tDim = zarrMetadata.TemporalDimension ?? FindDimension(primary, IsTimeDimension);

        var axes = zarrMetadata.Axes;
        if (sourceMetadata.Vertical is { StoredLevels: { Length: > 0 } levels } vertical && primary is not null)
        {
            var axisName = primary.DimensionNames.FirstOrDefault(name =>
                !IsSame(name, xDim) && !IsSame(name, yDim) && !IsSame(name, tDim));

            // Levels that do not describe every stored index cannot locate a slice, so no axis is declared
            // and a level request is rejected.
            if (axisName is not null && axes.All(axis => !IsSame(axis.Name, axisName)) &&
                primary.Shape[Array.IndexOf(primary.DimensionNames, axisName)] == levels.Length)
            {
                axes =
                [
                    ..axes,
                    new ZarrAxis(
                        axisName,
                        levels.Length,
                        levels,
                        levels[0],
                        levels[^1],
                        vertical.Units,
                        Positive: null),
                ];
            }
        }

        var hasSourceGrid = sourceMetadata.Extent is not null ||
            sourceMetadata.Resolution is { X: not 0, Y: not 0 };

        return zarrMetadata with
        {
            Srid = sourceMetadata.Srid > 0 ? sourceMetadata.Srid : zarrMetadata.Srid,
            Extent = sourceMetadata.Extent ?? zarrMetadata.Extent,
            SpatialXDimension = xDim,
            SpatialYDimension = yDim,
            TemporalDimension = tDim,
            Temporal = sourceMetadata.Temporal ?? zarrMetadata.Temporal,
            Axes = axes,
            YAxisAscending = sourceMetadata.HasYAxisOrientation || hasSourceGrid
                ? sourceMetadata.YAxisAscending : zarrMetadata.YAxisAscending,
        };
    }

    private static string? FindDimension(ZarrArrayMetadata? array, Func<string, bool> predicate)
        => array?.DimensionNames.FirstOrDefault(predicate);

    private static bool IsXDimension(string name)
        => name.ToLowerInvariant() is "x" or "lon" or "longitude";

    private static bool IsYDimension(string name)
        => name.ToLowerInvariant() is "y" or "lat" or "latitude";

    private static bool IsTimeDimension(string name)
        => name.ToLowerInvariant() is "t" or "time" or "datetime";

    private static bool IsSame(string? left, string? right)
        => left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string StepInput(string name)
        => $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.{name}";

    private static bool TryDecodeDataUri(string? artifactReference, out string json)
    {
        json = string.Empty;
        if (string.IsNullOrWhiteSpace(artifactReference))
        {
            return false;
        }

        // Format produced by GdalDataUri.Build: data:<content-type>;base64,<payload>
        const string marker = ";base64,";
        var markerIndex = artifactReference.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0 || !artifactReference.StartsWith("data:" + JobContentType, StringComparison.Ordinal))
        {
            return false;
        }

        var base64 = artifactReference[(markerIndex + marker.Length)..];
        try
        {
            json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            return !string.IsNullOrWhiteSpace(json);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

// One coverage scan submission; the tenant that requested it is recorded as the job's owner.
internal sealed record MultidimCoverageScanSubmission
{
    public required IExecutionJobStore JobStore { get; init; }

    public required IJobQueue JobQueue { get; init; }

    public required MultidimensionalCoverageRegistration Registration { get; init; }

    public string? TenantId { get; init; }
}
