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
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.Core.Features.Raster.ZarrParser;
using Microsoft.Extensions.Logging;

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

    public static MultidimArtifactMappingResult MapArtifact(
        string? artifactReference,
        MultidimensionalCoverageFormat format,
        IReadOnlyList<string> variables)
    {
        if (!TryDecodeDataUri(artifactReference, out var json))
        {
            return MultidimArtifactMappingResult.Failed(BuildProblem(MultidimensionalCoverageProblemCodes.UnsupportedLayout));
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("mdiminfo", out var mdim))
            {
                return MultidimArtifactMappingResult.Failed(BuildProblem(MultidimensionalCoverageProblemCodes.UnsupportedLayout));
            }

            var metadata = GdalMultidimensionalMetadataMapper.Map(mdim.GetRawText(), format, variables);
            metadata = ApplyArtifactEnrichments(metadata, root);
            var zarrError = ReadArtifactZarrError(root);
            return new MultidimArtifactMappingResult(metadata, Problem: null, ZarrConversionProblem: zarrError);
        }
        catch (MultidimensionalCoverageUnsupportedLayoutException ex)
        {
            return MultidimArtifactMappingResult.Failed(BuildProblem(ex.Code));
        }
        catch (JsonException)
        {
            return MultidimArtifactMappingResult.Failed(BuildProblem(MultidimensionalCoverageProblemCodes.UnsupportedLayout));
        }
        catch (InvalidOperationException)
        {
            return MultidimArtifactMappingResult.Failed(BuildProblem(MultidimensionalCoverageProblemCodes.UnsupportedLayout));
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
                rp.ValueKind == JsonValueKind.String &&
                rp.GetString() is { Length: > 0 } value)
            {
                rootPath = value;
                return true;
            }
        }
        catch (JsonException)
        {
            // fall through
        }

        return false;
    }

    public static async Task<DerivedZarrRegistrationResult> RegisterDerivedZarrAsync(
        DerivedZarrRegistrationContext input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var zarr = await ResolveOrRegisterStoreAsync(input, cancellationToken).ConfigureAwait(false);
        var rangeReader = input.RangeReaders?.FirstOrDefault(r => r.Provider == input.Registration.Provider);
        if (rangeReader is null)
        {
            return BuildDeferredResult(zarr, input);
        }

        return await ScanAndRecordDerivedZarrAsync(
                new DerivedZarrScanTarget { Zarr = zarr, RangeReader = rangeReader, Input = input },
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static MultidimensionalCoverageProblem BuildProblem(string code, string? zarrReasonCode = null)
    {
        var resolvedCode = string.IsNullOrWhiteSpace(code)
            ? MultidimensionalCoverageProblemCodes.ScanFailed
            : code;
        return new MultidimensionalCoverageProblem
        {
            Code = resolvedCode,
            Title = MultidimensionalCoverageProblemCodes.DescribeTitle(resolvedCode),
            Detail = MultidimensionalCoverageProblemCodes.DescribeSafeDetail(resolvedCode),
            ZarrReasonCode = zarrReasonCode ?? (MultidimensionalCoverageProblemCodes.IsZarrReasonCode(resolvedCode) ? resolvedCode : null),
        };
    }

    private static MultidimensionalCoverageMetadata ApplyArtifactEnrichments(
        MultidimensionalCoverageMetadata metadata,
        JsonElement root)
    {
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

    private static MultidimensionalCoverageProblem? ReadArtifactZarrError(JsonElement root)
    {
        if (!root.TryGetProperty("zarrError", out var errorEl) || errorEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var code = errorEl.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String
            ? codeEl.GetString()
            : null;
        return string.IsNullOrWhiteSpace(code) ? null : BuildProblem(code);
    }

    private static async Task<ZarrRegistration> ResolveOrRegisterStoreAsync(
        DerivedZarrRegistrationContext input,
        CancellationToken cancellationToken)
    {
        if (await TryGetRecordedStoreAsync(input, cancellationToken).ConfigureAwait(false) is { } recorded)
        {
            return recorded;
        }

        var registration = input.Registration;
        var existing = await input.ZarrStore.ListByLayerAsync(registration.LayerId, cancellationToken).ConfigureAwait(false);
        var byPath = existing.FirstOrDefault(candidate => MatchesDerivedLocation(candidate, registration, input.ZarrRootPath));
        if (byPath is not null)
        {
            return byPath;
        }

        return await input.ZarrStore.RegisterAsync(
            new ZarrRegistrationRequest
            {
                LayerId = registration.LayerId,
                Name = $"{registration.Name} (Zarr)",
                Description = $"Derived from multidimensional coverage {registration.Id}.",
                Provider = registration.Provider,
                Bucket = registration.Bucket,
                RootPath = input.ZarrRootPath,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ZarrRegistration?> TryGetRecordedStoreAsync(
        DerivedZarrRegistrationContext input,
        CancellationToken cancellationToken)
    {
        var recordedId = input.ExistingDerivedZarr?.ZarrStoreId ?? input.Registration.Metadata?.DerivedZarr?.ZarrStoreId;
        if (recordedId is not > 0)
        {
            return null;
        }

        var recorded = await input.ZarrStore.GetAsync(recordedId.Value, cancellationToken).ConfigureAwait(false);
        return recorded is not null && MatchesDerivedLocation(recorded, input.Registration, input.ZarrRootPath)
            ? recorded
            : null;
    }

    private static bool MatchesDerivedLocation(
        ZarrRegistration candidate,
        MultidimensionalCoverageRegistration registration,
        string zarrRootPath)
        => candidate.LayerId == registration.LayerId
           && candidate.Provider == registration.Provider
           && string.Equals(candidate.Bucket, registration.Bucket, StringComparison.Ordinal)
           && string.Equals(candidate.RootPath, zarrRootPath, StringComparison.Ordinal);

    private static DerivedZarrRegistrationResult BuildDeferredResult(
        ZarrRegistration zarr,
        DerivedZarrRegistrationContext input)
    {
        var version = MultidimDerivedZarrVersioning.ComputeDeferredVersion(zarr.Id, input.SourceMetadata);
        var reference = BuildReference(new DerivedReferenceBuildInput
        {
            Zarr = zarr,
            Version = version,
            Existing = input.ExistingDerivedZarr,
            RootVersion = zarr.RootVersion,
            Metadata = zarr.Metadata,
        });
        return new DerivedZarrRegistrationResult(reference, Problem: null);
    }

    private static async Task<DerivedZarrRegistrationResult> ScanAndRecordDerivedZarrAsync(
        DerivedZarrScanTarget target,
        CancellationToken cancellationToken)
    {
        var (zarr, rangeReader, input) = (target.Zarr, target.RangeReader, target.Input);
        try
        {
            var (metadata, rootVersion) = await RefreshDerivedZarrStoreMetadataAsync(target, cancellationToken)
                .ConfigureAwait(false);
            var version = await MultidimDerivedZarrVersioning.ComputeFromScannedStoreAsync(
                new DerivedZarrVersionInput
                {
                    RangeReader = rangeReader,
                    Bucket = input.Registration.Bucket,
                    RootPath = input.ZarrRootPath,
                    Metadata = metadata,
                },
                cancellationToken).ConfigureAwait(false);

            var reference = BuildReference(new DerivedReferenceBuildInput
            {
                Zarr = zarr,
                Version = version,
                Existing = input.ExistingDerivedZarr,
                RootVersion = rootVersion,
                Metadata = metadata,
            });
            return new DerivedZarrRegistrationResult(reference, Problem: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MultidimensionalCoverageLog.DerivedZarrScanDeferred(input.Logger, zarr.Id, ex.Message);
            return new DerivedZarrRegistrationResult(Reference: null, Problem: BuildDerivedZarrExceptionProblem(ex));
        }
    }

    private static async Task<(ZarrStoreMetadata Metadata, string? RootVersion)> RefreshDerivedZarrStoreMetadataAsync(
        DerivedZarrScanTarget target,
        CancellationToken cancellationToken)
    {
        var (zarr, rangeReader, input) = (target.Zarr, target.RangeReader, target.Input);
        var root = new ZarrStoreRoot(input.Registration.Bucket, input.ZarrRootPath);
        var rootVersion = await TryResolveRootVersionAsync(rangeReader, root, cancellationToken).ConfigureAwait(false);
        if (rootVersion is not null)
        {
            await input.ZarrStore
                .InvalidateMetadataIfRootVersionChangedAsync(
                    new ZarrRootVersionChange(zarr.Id, zarr.RootVersion, rootVersion), cancellationToken)
                .ConfigureAwait(false);
        }

        var metadata = await input.ZarrMetadataReader
            .ReadMetadataAsync(rangeReader, input.Registration.Bucket, input.ZarrRootPath, cancellationToken)
            .ConfigureAwait(false);
        if (input.SourceMetadata is { } sourceMetadata)
        {
            metadata = EnrichDerivedZarrMetadata(metadata, sourceMetadata);
        }

        var expectedRootVersion = rootVersion ?? zarr.RootVersion;
        var applied = await input.ZarrStore
            .UpdateMetadataAsync(new ZarrMetadataUpdate(zarr.Id, metadata, expectedRootVersion), cancellationToken)
            .ConfigureAwait(false);
        return applied
            ? (metadata, rootVersion)
            : await ReadSupersedingMetadataAsync(input.ZarrStore, zarr.Id, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(ZarrStoreMetadata Metadata, string? RootVersion)> ReadSupersedingMetadataAsync(
        IZarrStore store,
        long registrationId,
        CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(registrationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Zarr registration {registrationId} does not exist.");
        return current.Metadata is { } metadata
            ? (metadata, current.RootVersion)
            : throw new InvalidOperationException($"Zarr registration {registrationId} metadata refresh was superseded.");
    }

    internal static MultidimensionalCoverageProblem BuildDerivedZarrExceptionProblem(Exception ex)
        => ZarrSupportMatrix.FindReasonCode(ex) is { } zarrReasonCode
            ? BuildProblem(zarrReasonCode, zarrReasonCode)
            : BuildProblem(MultidimensionalCoverageProblemCodes.DerivedZarrFailed);

    private static async Task<string?> TryResolveRootVersionAsync(
        ICloudRangeReader rangeReader,
        ZarrStoreRoot root,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ZarrRootVersion.ResolveAsync(rangeReader, root, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static MultidimensionalDerivedZarrReference BuildReference(DerivedReferenceBuildInput input)
    {
        var unchanged = input.Existing is not null
            && input.Existing.ZarrStoreId == input.Zarr.Id
            && string.Equals(input.Existing.Version, input.Version, StringComparison.Ordinal);

        return new MultidimensionalDerivedZarrReference
        {
            ZarrStoreId = input.Zarr.Id,
            Version = input.Version,
            RootVersion = input.RootVersion ?? input.Zarr.RootVersion,
            ZarrFormat = input.Metadata is null
                ? input.Existing?.ZarrFormat
                : input.Metadata.ZarrFormat == ZarrFormatVersion.V3 ? "v3" : "v2",
            PrimaryVariable = input.Metadata?.PrimaryVariable ?? input.Existing?.PrimaryVariable,
            RecordedAt = unchanged ? input.Existing!.RecordedAt : DateTimeOffset.UtcNow,
        };
    }

    private sealed record DerivedZarrScanTarget
    {
        public required ZarrRegistration Zarr { get; init; }
        public required ICloudRangeReader RangeReader { get; init; }
        public required DerivedZarrRegistrationContext Input { get; init; }
    }

    private sealed record DerivedReferenceBuildInput
    {
        public required ZarrRegistration Zarr { get; init; }
        public required string Version { get; init; }
        public MultidimensionalDerivedZarrReference? Existing { get; init; }
        public string? RootVersion { get; init; }
        public ZarrStoreMetadata? Metadata { get; init; }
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

        var target = new DerivedAxisTarget { Primary = primary, XDim = xDim, YDim = yDim, TDim = tDim };
        var axes = AppendSourceVerticalAxis(zarrMetadata.Axes, sourceMetadata, target);
        var hasSourceGrid = sourceMetadata.Extent is not null ||
            sourceMetadata.Resolution is { X: not 0, Y: not 0 };

        return zarrMetadata with
        {
            Srid = sourceMetadata.Srid > 0 ? sourceMetadata.Srid : zarrMetadata.Srid,
            Extent = sourceMetadata.Extent ?? zarrMetadata.Extent,
            SpatialXDimension = xDim,
            SpatialYDimension = yDim,
            TemporalDimension = tDim,
            Temporal = ResolveDerivedTemporal(zarrMetadata, sourceMetadata, target),
            Axes = axes,
            YAxisAscending = sourceMetadata.HasYAxisOrientation || hasSourceGrid
                ? sourceMetadata.YAxisAscending : zarrMetadata.YAxisAscending,
            EnrichedFromSource = true,
        };
    }

    // Zarr temporal indexers interpolate evenly between Start and End, so only regular ascending
    // source time axes matching the stored dimension length can be carried onto the derived store.
    private static TemporalExtent? ResolveDerivedTemporal(
        ZarrStoreMetadata zarrMetadata,
        MultidimensionalCoverageMetadata sourceMetadata,
        DerivedAxisTarget target)
    {
        if (sourceMetadata.Temporal is not { } sourceTemporal)
        {
            return zarrMetadata.Temporal;
        }

        if (CoversStoredTimeSteps(sourceTemporal, target) && HasIndexableInstants(sourceTemporal))
        {
            return sourceTemporal;
        }

        return zarrMetadata.Temporal is { } readerTemporal && CoversStoredTimeSteps(readerTemporal, target)
            ? readerTemporal
            : null;
    }

    private static bool CoversStoredTimeSteps(TemporalExtent temporal, DerivedAxisTarget target)
    {
        if (target.Primary is not { } primary || target.TDim is not { } timeDimension)
        {
            return true;
        }

        var dimensionIndex = Array.IndexOf(primary.DimensionNames, timeDimension);
        return dimensionIndex < 0 || primary.Shape[dimensionIndex] == temporal.StepCount;
    }

    private static bool HasIndexableInstants(TemporalExtent temporal)
        => temporal.StoredInstants is not { } instants
            || (instants.Length == temporal.StepCount && TemporalExtent.IsEvenlySpacedAscending(instants));

    private static ZarrAxis[] AppendSourceVerticalAxis(
        ZarrAxis[] existingAxes,
        MultidimensionalCoverageMetadata sourceMetadata,
        DerivedAxisTarget target)
    {
        if (sourceMetadata.Vertical is not { StoredLevels: { Length: > 0 } levels } vertical || target.Primary is null)
        {
            return existingAxes;
        }

        var axisName = ResolveSourceVerticalAxisName(sourceMetadata, target);
        if (axisName is null
            || existingAxes.Any(axis => IsSame(axis.Name, axisName))
            || target.Primary.Shape[Array.IndexOf(target.Primary.DimensionNames, axisName)] != levels.Length)
        {
            return existingAxes;
        }

        return
        [
            ..existingAxes,
            new ZarrAxis(
                axisName,
                levels.Length,
                levels,
                levels[0],
                levels[^1],
                vertical.Units,
                Positive: sourceMetadata.Conventions?.Vertical?.Positive),
        ];
    }

    private static string? ResolveSourceVerticalAxisName(
        MultidimensionalCoverageMetadata sourceMetadata,
        DerivedAxisTarget target)
    {
        var primary = target.Primary!;
        var declaredName = sourceMetadata.Vertical?.DimensionName
            ?? sourceMetadata.Conventions?.Vertical?.CoordinateName
            ?? sourceMetadata.Variables
                .SelectMany(static variable => variable.Dimensions)
                .FirstOrDefault(static dimension => dimension.Axis == MultidimensionalAxisKind.Vertical)
                ?.Name;

        if (!string.IsNullOrWhiteSpace(declaredName))
        {
            return primary.DimensionNames.FirstOrDefault(name =>
                IsSame(name, declaredName) && !IsSame(name, target.XDim) && !IsSame(name, target.YDim) && !IsSame(name, target.TDim));
        }

        return primary.DimensionNames.FirstOrDefault(name =>
            !IsSame(name, target.XDim)
            && !IsSame(name, target.YDim)
            && !IsSame(name, target.TDim)
            && VerticalExtent.IsRecognizedDimensionName(name));
    }

    private sealed record DerivedAxisTarget
    {
        public ZarrArrayMetadata? Primary { get; init; }
        public string? XDim { get; init; }
        public string? YDim { get; init; }
        public string? TDim { get; init; }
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

internal sealed record MultidimArtifactMappingResult(
    MultidimensionalCoverageMetadata? Metadata,
    MultidimensionalCoverageProblem? Problem,
    MultidimensionalCoverageProblem? ZarrConversionProblem)
{
    public static MultidimArtifactMappingResult Failed(MultidimensionalCoverageProblem problem)
        => new(null, problem, null);
}

internal sealed record DerivedZarrRegistrationContext
{
    public required IZarrStore ZarrStore { get; init; }
    public required ZarrMetadataExtractor ZarrMetadataReader { get; init; }
    public required IEnumerable<ICloudRangeReader> RangeReaders { get; init; }
    public required MultidimensionalCoverageRegistration Registration { get; init; }
    public required string ZarrRootPath { get; init; }
    public MultidimensionalCoverageMetadata? SourceMetadata { get; init; }
    public MultidimensionalDerivedZarrReference? ExistingDerivedZarr { get; init; }
    public required ILogger Logger { get; init; }
}

internal sealed record DerivedZarrRegistrationResult(
    MultidimensionalDerivedZarrReference? Reference,
    MultidimensionalCoverageProblem? Problem);

// One coverage scan submission; the tenant that requested it is recorded as the job's owner.
internal sealed record MultidimCoverageScanSubmission
{
    public required IExecutionJobStore JobStore { get; init; }

    public required IJobQueue JobQueue { get; init; }

    public required MultidimensionalCoverageRegistration Registration { get; init; }

    public string? TenantId { get; init; }
}
