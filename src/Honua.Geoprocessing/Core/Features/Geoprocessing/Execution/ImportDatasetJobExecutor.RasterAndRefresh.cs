// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class ImportDatasetJobExecutor
{
    private readonly record struct PublishedImportOutcome(
        PublishedLayerSummary? Layer,
        string? PhysicalTable,
        JobExecutionResult? Failure);

    private readonly record struct ExistingLayerRefreshResult(
        PublishedLayerSummary? Layer,
        JobExecutionResult? Failure);

    private sealed record PublishAfterImportContext
    {
        public required ExecutionJobRecord Job { get; init; }

        public required IJobExecutionContext Context { get; init; }

        public required IServiceProvider Services { get; init; }

        public required string ConnectionString { get; init; }

        public required PublicationTarget Target { get; init; }

        public required ImportResult ImportResult { get; init; }

        public required ILayerPublishingService PublishingService { get; init; }
    }

    private sealed record ImportedPublication
    {
        public required ImportedSnapshotRefresher.Refresh Refresh { get; init; }

        public required string ConnectionString { get; init; }

        public required LayerPublishRequest Request { get; init; }

        public required ImportResult Imported { get; init; }
    }

    private sealed record RasterOnlyTarget(IRasterImportService Service, int LayerId, SupportedRasterFormat Format);

    private sealed record RasterOnlyImportContext
    {
        public required ExecutionJobRecord Job { get; init; }

        public required IJobExecutionContext Context { get; init; }

        public required ImportDatasetInputs Request { get; init; }

        public required string SourcePath { get; init; }

        public required RasterOnlyTarget Target { get; init; }

        public required DateTimeOffset StartedAt { get; init; }
    }

    private sealed record ProvenanceRecord
    {
        public required string OperationId { get; init; }

        public required ImportDatasetInputs Request { get; init; }

        public required string Format { get; init; }

        public string? ImportedTable { get; init; }

        public int? FeatureCount { get; init; }

        public int? DetectedSrid { get; init; }

        public required int LayerId { get; init; }

        public required string LayerName { get; init; }

        public required int TilesGenerated { get; init; }

        public required DateTimeOffset StartedAt { get; init; }

        public required DateTimeOffset CompletedAt { get; init; }

        public required IReadOnlyList<string> Warnings { get; init; }
    }

    private async Task<PublishedImportOutcome> PublishAfterImportAsync(
        PublishAfterImportContext publish,
        CancellationToken cancellationToken)
    {
        var publication = CreateImportedPublication(publish);

        // The table rows are already committed. Refresh any already-published layer's snapshot
        // and tiles with CancellationToken.None before honouring post-commit cancellation so the
        // layer never stays on the previous rows.
        var refreshedExisting = await TryRefreshExistingPublishedLayerAsync(publication, publish.Job.OperationId)
            .ConfigureAwait(false);
        if (refreshedExisting.Failure is { } refreshFailure)
        {
            return new PublishedImportOutcome(null, null, refreshFailure);
        }

        await publish.Context.ReportProgressAsync(45, "Imported source rows", cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await publish.Context.ReportProgressAsync(55, "Publishing imported layer", cancellationToken).ConfigureAwait(false);
        await publish.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

        var layerResult = refreshedExisting.Layer is { } existingLayer
            ? new ExistingLayerRefreshResult(existingLayer, Failure: null)
            : await PublishNewLayerAsync(publish, publication.Request, cancellationToken).ConfigureAwait(false);
        if (layerResult.Failure is { } publishFailure)
        {
            return new PublishedImportOutcome(null, null, publishFailure);
        }

        await publish.Context.ReportProgressAsync(70, "Published typed layer", cancellationToken).ConfigureAwait(false);
        return new PublishedImportOutcome(layerResult.Layer, publication.Imported.PhysicalTableName!, Failure: null);
    }

    private ImportedPublication CreateImportedPublication(PublishAfterImportContext publish)
    {
        var importResult = publish.ImportResult;
        var physicalTable = string.IsNullOrWhiteSpace(importResult.PhysicalTableName)
            ? importResult.TableName
            : importResult.PhysicalTableName!;
        var resolvedSchema = importResult.Schema is { Length: > 0 } importedSchema
            ? importedSchema
            : publish.Target.OperationalSchema;
        return new ImportedPublication
        {
            Refresh = new(publish.Services, ex => Log.SnapshotRefreshFailed(_logger, publish.Job.OperationId, ex)),
            ConnectionString = publish.ConnectionString,
            Request = publish.Target.RequestFor(resolvedSchema, physicalTable, importResult),
            Imported = importResult with { Schema = resolvedSchema, PhysicalTableName = physicalTable }
        };
    }

    private async Task<ExistingLayerRefreshResult> PublishNewLayerAsync(
        PublishAfterImportContext publish,
        LayerPublishRequest publishRequest,
        CancellationToken cancellationToken)
    {
        try
        {
            var layer = await publish.PublishingService
                .PublishLayerAsync(publish.ConnectionString, publishRequest, cancellationToken)
                .ConfigureAwait(false);
            return new ExistingLayerRefreshResult(layer, Failure: null);
        }
        catch (LayerPublishingException ex)
        {
            Log.FlattenFailed(_logger, publish.Job.OperationId, ex);
            return new ExistingLayerRefreshResult(null, JobExecutionResult.Failed($"{PublishFailedAfterImport}: {ex.Message}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.FlattenFailed(_logger, publish.Job.OperationId, ex);
            return new ExistingLayerRefreshResult(null, JobExecutionResult.Failed($"{PublishFailedAfterImport}: {ex.GetType().Name}."));
        }
    }

    private async Task<ExistingLayerRefreshResult> TryRefreshExistingPublishedLayerAsync(
        ImportedPublication publication,
        string operationId)
    {
        try
        {
            var refreshed = await RefreshPublishedLayerAsync(publication, CancellationToken.None).ConfigureAwait(false);
            return new ExistingLayerRefreshResult(refreshed, Failure: null);
        }
        catch (LayerPublishingException ex)
        {
            Log.FlattenFailed(_logger, operationId, ex);
            return new ExistingLayerRefreshResult(null, JobExecutionResult.Failed($"{PublishFailedAfterImport}: {ex.Message}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.FlattenFailed(_logger, operationId, ex);
            return new ExistingLayerRefreshResult(null, JobExecutionResult.Failed($"{PublishFailedAfterImport}: {ex.GetType().Name}."));
        }
    }

    private static async Task<PublishedLayerSummary?> RefreshPublishedLayerAsync(
        ImportedPublication publication,
        CancellationToken cancellationToken)
    {
        var (refresh, connectionString, request, imported) =
            (publication.Refresh, publication.ConnectionString, publication.Request, publication.Imported);
        var publishing = refresh.Services.GetRequiredService<ILayerPublishingService>();
        var existingLayerId = await publishing
            .FindPublishedSourceLayerAsync(connectionString, request, cancellationToken)
            .ConfigureAwait(false);
        if (existingLayerId is null)
        {
            return null;
        }

        var layers = await publishing
            .ListPublishedLayersAsync(connectionString, request.ServiceName!, cancellationToken)
            .ConfigureAwait(false);
        var existingLayer = layers.FirstOrDefault(layer => layer.StorageLayerId == existingLayerId);
        if (existingLayer is null)
        {
            return null;
        }

        var refreshed = await ImportedSnapshotRefresher.RefreshAsync(refresh, imported, cancellationToken).ConfigureAwait(false);
        if (!refreshed.Success)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Unknown, refreshed.ErrorMessage!, existingLayerId);
        }

        return existingLayer;
    }

    private static RasterOnlyTarget? TryResolveRasterOnlyImport(IServiceProvider services, ImportDatasetInputs request)
        => request.RasterLayerId is { } rasterLayerId
            && services.GetService<IRasterImportService>() is { } rasterService
            && rasterService.DetectFormat(request.FileName) is { } rasterFormat
            ? new RasterOnlyTarget(rasterService, rasterLayerId, rasterFormat)
            : null;

    private async Task<JobExecutionResult> ExecuteRasterOnlyImportAsync(
        RasterOnlyImportContext run,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await run.Context.ReportProgressAsync(20, "Tiling raster", cancellationToken).ConfigureAwait(false);
        await run.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

        RasterImportResult rasterResult;
        try
        {
            rasterResult = await run.Target.Service
                .ImportAsync(CreateRasterImportRequest(run), progress: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.TileFailed(_logger, run.Job.OperationId, ex);
            var reason = ex is RasterStorageUnavailableException ? ex.Message : ex.GetType().Name;
            return JobExecutionResult.Failed($"{HandledProcessId} failed during raster tiling: {reason.TrimEnd('.')}.");
        }

        if (!rasterResult.Success)
        {
            return JobExecutionResult.Failed(
                $"{HandledProcessId} failed during raster tiling: {rasterResult.ErrorMessage ?? "unknown error"}.");
        }

        return await RecordRasterProvenanceAsync(run, rasterResult, cancellationToken).ConfigureAwait(false);
    }

    private static RasterImportRequest CreateRasterImportRequest(RasterOnlyImportContext run) => new()
    {
        LayerId = run.Target.LayerId,
        Name = run.Request.LayerName,
        Description = run.Request.Description,
        FilePath = run.SourcePath,
        FileName = run.Request.FileName,
        Format = run.Target.Format,
        Srid = run.Request.SourceSrid
    };

    private static async Task<JobExecutionResult> RecordRasterProvenanceAsync(
        RasterOnlyImportContext run,
        RasterImportResult rasterResult,
        CancellationToken cancellationToken)
    {
        var completedAt = DateTimeOffset.UtcNow;
        var serviceName = string.IsNullOrWhiteSpace(run.Request.ServiceName) ? "default" : run.Request.ServiceName!;
        var provenance = BuildProvenance(new ProvenanceRecord
        {
            OperationId = run.Job.OperationId,
            Request = run.Request,
            Format = run.Target.Format.ToString(),
            LayerId = run.Target.LayerId,
            LayerName = run.Request.LayerName,
            TilesGenerated = rasterResult.TilesGenerated,
            StartedAt = run.StartedAt,
            CompletedAt = completedAt,
            Warnings = rasterResult.Warnings,
        });
        await run.Context.AppendLogAsync(
            new ExecutionLogEntry
            {
                Timestamp = completedAt,
                Level = ExecutionLogLevel.Info,
                Message = $"Imported raster '{run.Request.FileName}' into layer {run.Target.LayerId} ({rasterResult.TilesGenerated} raster tiles).",
                Phase = "Provenance",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceFile"] = run.Request.FileName,
                    ["layerId"] = run.Target.LayerId.ToString(CultureInfo.InvariantCulture),
                    ["serviceName"] = serviceName,
                    ["tilesGenerated"] = rasterResult.TilesGenerated.ToString(CultureInfo.InvariantCulture)
                }
            },
            cancellationToken).ConfigureAwait(false);
        await run.Context.PublishArtifactAsync(provenance, cancellationToken).ConfigureAwait(false);
        await run.Context.ReportProgressAsync(100, "Import completed", cancellationToken).ConfigureAwait(false);
        return JobExecutionResult.Succeeded(rasterResult.Warnings.Count > 0 ? rasterResult.Warnings : null);
    }

    private static string BuildProvenance(ProvenanceRecord record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "ImportProvenance");
            writer.WriteString("processId", HandledProcessId);
            writer.WriteString("operationId", record.OperationId);
            writer.WriteString("sourceFile", record.Request.FileName);
            writer.WriteString("format", record.Format);
            WriteOptionalProvenanceFields(writer, record);
            writer.WriteNumber("layerId", record.LayerId);
            writer.WriteString("layerName", record.LayerName);
            writer.WriteString("serviceName", string.IsNullOrWhiteSpace(record.Request.ServiceName) ? "default" : record.Request.ServiceName!);
            writer.WriteNumber("tilesGenerated", record.TilesGenerated);
            writer.WriteString("startedAt", record.StartedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("completedAt", record.CompletedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteNumber("durationSeconds", (record.CompletedAt - record.StartedAt).TotalSeconds);
            writer.WriteStartArray("warnings");
            foreach (var warning in record.Warnings)
            {
                writer.WriteStringValue(warning);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return ProvenanceDataUriPrefix + Convert.ToBase64String(buffer.ToArray());
    }

    private static void WriteOptionalProvenanceFields(Utf8JsonWriter writer, ProvenanceRecord record)
    {
        if (record.Request.SourceUrl is not null)
        {
            writer.WriteString("sourceUrl", record.Request.SourceUrl);
        }

        if (record.ImportedTable is not null)
        {
            writer.WriteString("importedTable", record.ImportedTable);
        }

        if (record.FeatureCount is { } featureCount)
        {
            writer.WriteNumber("featureCount", featureCount);
        }

        if (record.DetectedSrid is { } detectedSrid)
        {
            writer.WriteNumber("detectedSrid", detectedSrid);
        }
    }
}
