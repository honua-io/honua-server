// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing;

internal sealed partial class StagedRasterImportCoordinator
{
    private static async Task<ExecutionJobDefinition?> ResolveNativeWorkloadAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var registry = services.GetService<IExecutionJobDefinitionRegistry>();
        if (registry is null)
        {
            return null;
        }

        var definitions = await registry.ListAsync(cancellationToken).ConfigureAwait(false);
        var nativeDefs = definitions
            .Where(static d => d.Kind == ExecutionJobKind.Geoprocessing
                && !string.Equals(d.RuntimeProfile, CustomCode.CustomCodeJobContract.RuntimeProfile, StringComparison.Ordinal))
            .ToArray();
        return nativeDefs.FirstOrDefault(static d =>
                !string.Equals(d.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal)
                && string.Equals(RuntimeProfiles.Normalize(d.RuntimeProfile), RuntimeProfiles.Native, StringComparison.Ordinal))
            ?? nativeDefs.FirstOrDefault(static d =>
                string.Equals(d.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal));
    }

    private static ExecutionJobRecord BuildExecutionJobRecord(DispatchJobInput input, ExecutionJobDefinition? workload)
    {
        var now = DateTimeOffset.UtcNow;
        var parameters = BuildJobParameters(input, workload);
        var backend = workload?.Backend ?? LocalBatchComputeBackend.BackendId;
        var targetKind = workload?.TargetKind ?? BatchComputeTargetKind.KubernetesJob;
        return new ExecutionJobRecord
        {
            OperationId = input.OperationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Queued",
            Audit = new OperationAuditInfo { TenantId = input.Request.TenantId },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = targetKind,
                Backend = backend,
                WorkloadName = StagedRasterImportConstants.ProcessId,
                RuntimeProfile = RuntimeProfiles.Native,
                ContractVersion = RasterSourceContract.JobContractVersion,
                Parameters = parameters,
            },
        };
    }

    private static Dictionary<string, string> BuildJobParameters(DispatchJobInput input, ExecutionJobDefinition? workload)
    {
        var parameters = workload is not null
            ? new Dictionary<string, string>(workload.Parameters, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var req = input.Request;
        parameters[ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = StagedRasterImportConstants.ProcessId;
        parameters[ExecutionJobParameterKeys.GeoprocessingStepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(input.Source.Descriptor);
        parameters[ExecutionJobParameterKeys.GeoprocessingOutputRegistrationPrefix + StagedRasterImportConstants.OutputName] =
            $"{input.NormalizedTarget}:{req.LayerId.ToString(CultureInfo.InvariantCulture)}";
        parameters[StagedRasterImportConstants.ParamLayerId] = req.LayerId.ToString(CultureInfo.InvariantCulture);
        parameters[StagedRasterImportConstants.ParamName] = req.Name.Trim();
        parameters[StagedRasterImportConstants.ParamTarget] = input.NormalizedTarget;
        parameters[StagedRasterImportConstants.ParamOverviewFactors] = string.Join(",",
            (req.OverviewFactors ?? StagedRasterImportConstants.DefaultOverviewFactors).Select(static f => f.ToString(CultureInfo.InvariantCulture)));
        parameters[StagedRasterImportConstants.ParamSecondBandIsAlpha] = input.Source.SecondBandIsAlpha ? "true" : "false";
        parameters[StagedRasterImportConstants.ParamFourthBandIsAlpha] = input.Source.FourthBandIsAlpha ? "true" : "false";
        AddOptionalParameters(parameters, req, input.Source.Claim);
        return parameters;
    }

    private static void AddOptionalParameters(
        Dictionary<string, string> parameters,
        StagedRasterImportSubmitRequest req,
        StagedArtifactClaim? claim)
    {
        if (!string.IsNullOrWhiteSpace(req.Description)) parameters[StagedRasterImportConstants.ParamDescription] = req.Description;
        if (req.AcquisitionDate.HasValue) parameters[StagedRasterImportConstants.ParamAcquisitionDate] = req.AcquisitionDate.Value.ToString("O", CultureInfo.InvariantCulture);
        if (req.Srid.HasValue)
        {
            var sridText = req.Srid.Value.ToString(CultureInfo.InvariantCulture);
            parameters[StagedRasterImportConstants.ParamSrid] = sridText;
            parameters[StagedRasterImportConstants.ParamStepSrid] = sridText;
        }

        if (req.NoData.HasValue)
        {
            var noDataText = req.NoData.Value.ToString("R", CultureInfo.InvariantCulture);
            parameters[StagedRasterImportConstants.ParamNoData] = noDataText;
            parameters[StagedRasterImportConstants.ParamStepNoData] = noDataText;
        }

        if (req.TileZoomLevels is { Length: > 0 })
        {
            parameters[StagedRasterImportConstants.ParamTileZoomLevels] =
                string.Join(",", req.TileZoomLevels.Select(static z => z.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(req.WorldFileContent)) parameters[StagedRasterImportConstants.ParamWorldFileContent] = req.WorldFileContent;
        if (!string.IsNullOrWhiteSpace(req.PrjFileContent)) parameters[StagedRasterImportConstants.ParamPrjFileContent] = req.PrjFileContent;
        if (claim is not null)
        {
            parameters[StagedRasterImportConstants.ParamStagedUploadReference] = claim.Reference;
            parameters[StagedRasterImportConstants.ParamStagedUploadOwner] = claim.OwnerId;
            parameters[StagedRasterImportConstants.ParamStagedUploadHolderId] = claim.HolderId;
        }
    }

    private static string ValidateSubmitRequest(StagedRasterImportSubmitRequest request)
    {
        if (request.LayerId <= 0)
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "'layerId' must be a positive integer.");
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "'name' is required.");

        var hasStaged = !string.IsNullOrWhiteSpace(request.StagedReference);
        var hasCatalogSource = request.SourceCogRasterId.HasValue || request.SourceLayerId.HasValue;
        if (hasStaged == hasCatalogSource)
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Provide either 'stagedReference' or a registered object source ('sourceCogRasterId' / 'sourceLayerId'), not both.");
        if (request.Srid is <= 0)
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "'srid' must be a positive EPSG integer.");
        if (request.NoData.HasValue && !double.IsFinite(request.NoData.Value))
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "'noData' must be finite.");

        ValidateOptionalSidecars(request);
        return NormalizeTarget(request.Target);
    }

    private static void ValidateOptionalSidecars(StagedRasterImportSubmitRequest request)
    {
        var hasWorld = !string.IsNullOrWhiteSpace(request.WorldFileContent);
        var hasPrj = !string.IsNullOrWhiteSpace(request.PrjFileContent);
        if (!hasWorld && !hasPrj)
        {
            return;
        }

        if (request.SourceCogRasterId.HasValue || request.SourceLayerId.HasValue)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.InvalidRequest,
                "Sidecar files ('worldFileContent' / 'prjFileContent') are only supported for staged uploads, not registered cloud COG sources.");
        }

        if (hasWorld && Encoding.UTF8.GetByteCount(request.WorldFileContent!) > StagedRasterImportConstants.MaxSidecarBytes)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.InvalidRequest,
                "'worldFileContent' exceeds the 64 KiB limit.");
        }

        if (hasPrj && Encoding.UTF8.GetByteCount(request.PrjFileContent!) > StagedRasterImportConstants.MaxSidecarBytes)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.InvalidRequest,
                "'prjFileContent' exceeds the 64 KiB limit.");
        }
    }

    private static string NormalizeTarget(string? rawTarget)
    {
        var target = string.IsNullOrWhiteSpace(rawTarget)
            ? StagedRasterImportConstants.PostgisTarget
            : rawTarget.Trim().ToLowerInvariant();
        if (target is not (StagedRasterImportConstants.PostgisTarget or StagedRasterImportConstants.CogCatalogTarget))
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.InvalidRequest,
                "'target' must be 'postgis' or 'cog-catalog'.");
        }

        return target;
    }

    private static async Task EnsureLayerExistsAsync(IServiceProvider services, int layerId, CancellationToken cancellationToken)
    {
        var graphProvider = services.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var exists = snapshot.Graph.Publications.Any(publication =>
            snapshot.IsRoutable(publication)
            && snapshot.ResolveStorageLayerId(publication, resource: null) == layerId);
        if (!exists)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.NotFound, $"Layer {layerId} does not exist.");
        }
    }

    private (IExecutionJobStore JobStore, IJobQueue JobQueue, IGeoprocessingOutputObjectStore OutputStore)
        RequireDurableSubstrate(IServiceProvider services)
    {
        var jobStore = services.GetService<IExecutionJobStore>();
        var jobQueue = services.GetService<IJobQueue>();
        var outputStore = services.GetService<IGeoprocessingOutputObjectStore>();
        if (jobStore is null || jobQueue is null || outputStore is null || !stagingOptions.CurrentValue.Enabled)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.ServiceUnavailable,
                "Durable staged raster import requires the execution-job substrate and Geoprocessing:OutputStaging to be enabled.");
        }

        return (jobStore, jobQueue, outputStore);
    }

    private static string ComputeOperationId(StagedRasterImportSubmitRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return $"raster-ingest-{Guid.NewGuid():N}";
        }

        var scope = $"{request.TenantId ?? "default"}|{request.LayerId.ToString(CultureInfo.InvariantCulture)}|{request.IdempotencyKey.Trim()}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))).ToLowerInvariant();
        return $"raster-ingest-{hash[..24]}";
    }

    private static async Task<ExecutionJobRecord?> TryGetExistingIdempotentJobAsync(
        IExecutionJobStore jobStore,
        StagedRasterImportStatusQuery query,
        CancellationToken cancellationToken)
    {
        var existing = await jobStore.GetAsync(query.JobId, cancellationToken).ConfigureAwait(false);
        return IsVisibleRasterImportJob(existing, query.TenantId) ? existing : null;
    }

    private static bool IsVisibleRasterImportJob(ExecutionJobRecord? job, string? tenantId)
        => job is not null
            && string.Equals(job.Spec.WorkloadName, StagedRasterImportConstants.ProcessId, StringComparison.Ordinal)
            && string.Equals(job.Audit.TenantId ?? string.Empty, tenantId ?? string.Empty, StringComparison.Ordinal);

    private static bool HasRegisteredRasterId(AnalysisResultPackage? package)
        => package is not null && package.Artifacts.Any(static a =>
            a.Metadata.ContainsKey(RasterOutputArtifactMetadata.RegisteredCatalogRasterId));

    private static AnalysisResultPackage BuildFallbackPackage(IServiceProvider services, ExecutionJobRecord job)
    {
        if (services.GetService<IProcessCatalog>() is { } catalog)
        {
            return GeoprocessingResultPackageFactory.Create(job, catalog);
        }

        var artifacts = job.ArtifactReferences
            .Select((reference, index) => BuildFallbackArtifactRef(job.OperationId, reference, index))
            .Where(static a => a is not null)
            .Select(static a => a!)
            .ToArray();
        return AnalysisResultPackage.CreateCompleted(
            $"{job.OperationId}:v{job.Version}",
            new ResultSummary { Title = "Staged raster import", Description = "Produced staged raster artifact." },
            artifacts,
            [],
            new ProvenanceRecord { Sources = [], ProcessDefinitions = [StagedRasterImportConstants.ProcessId] });
    }

    private static ArtifactRef? BuildFallbackArtifactRef(string operationId, string reference, int index)
    {
        if (!RasterOutputJson.TryDeserialize(reference, out var descriptor) || descriptor is null)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RasterOutputArtifactMetadata.OutputName] = descriptor.OutputName,
            [RasterOutputArtifactMetadata.SizeBytes] = descriptor.Content.SizeBytes.ToString(CultureInfo.InvariantCulture),
        };
        if (descriptor.Content.Checksum is { } cs) metadata[RasterOutputArtifactMetadata.Checksum] = $"{cs.Algorithm}:{cs.Value}";
        if (descriptor.Grid is { } grid)
        {
            metadata[RasterOutputArtifactMetadata.GridWidth] = grid.Width.ToString(CultureInfo.InvariantCulture);
            metadata[RasterOutputArtifactMetadata.GridHeight] = grid.Height.ToString(CultureInfo.InvariantCulture);
            metadata[RasterOutputArtifactMetadata.GridBandCount] = grid.BandCount.ToString(CultureInfo.InvariantCulture);
        }

        return new ArtifactRef
        {
            ArtifactId = $"{operationId}:artifact:{index + 1}",
            Kind = ArtifactKind.Raster,
            Label = descriptor.OutputName,
            ContentType = descriptor.Content.MediaType,
            Metadata = metadata,
        };
    }

    private static StagedRasterImportJobStatus ProjectJobStatus(ExecutionJobRecord job, AnalysisResultPackage? package)
    {
        var p = job.Spec.Parameters;
        var layerId = int.TryParse(p.GetValueOrDefault(StagedRasterImportConstants.ParamLayerId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLayer)
            ? parsedLayer : 0;
        var artifactMeta = package is { Artifacts.Count: > 0 } ? package.Artifacts[0].Metadata : null;
        var rasterId = TryReadLong(artifactMeta, RasterOutputArtifactMetadata.RegisteredCatalogRasterId);
        var effectiveStatus = job.Status == ExecutionJobStatus.Succeeded && !rasterId.HasValue
            ? "Finalizing"
            : job.Status.ToString();

        return new StagedRasterImportJobStatus
        {
            JobId = job.OperationId,
            Status = effectiveStatus,
            StatusUrl = $"/api/v1/admin/import/raster/jobs/{job.OperationId}",
            CancelUrl = $"/api/v1/admin/import/raster/jobs/{job.OperationId}/cancel",
            LayerId = layerId,
            Name = p.GetValueOrDefault(StagedRasterImportConstants.ParamName) ?? job.OperationId,
            Target = p.GetValueOrDefault(StagedRasterImportConstants.ParamTarget) ?? StagedRasterImportConstants.PostgisTarget,
            Phase = job.CurrentPhase,
            PercentComplete = job.PercentComplete,
            RasterId = rasterId,
            Width = TryReadInt(artifactMeta, RasterOutputArtifactMetadata.GridWidth),
            Height = TryReadInt(artifactMeta, RasterOutputArtifactMetadata.GridHeight),
            BandCount = TryReadInt(artifactMeta, RasterOutputArtifactMetadata.GridBandCount),
            Srid = TryReadInt(artifactMeta, RasterOutputArtifactMetadata.RegisteredSrid),
            StatisticsBands = TryReadInt(artifactMeta, RasterOutputArtifactMetadata.RegisteredStatisticsBands),
            OverviewFactorsBuilt = TryReadIntArray(artifactMeta, RasterOutputArtifactMetadata.RegisteredOverviewFactors),
            Checksum = artifactMeta?.GetValueOrDefault(RasterOutputArtifactMetadata.Checksum),
            ErrorMessage = job.ErrorMessage,
            CreatedAt = job.CreatedAt,
            UpdatedAt = job.UpdatedAt,
            CompletedAt = job.CompletedAt,
        };
    }

    private static long? TryReadLong(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var raw)
            && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int? TryReadInt(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int[]? TryReadIntArray(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null && metadata.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray()
            : null;
}
