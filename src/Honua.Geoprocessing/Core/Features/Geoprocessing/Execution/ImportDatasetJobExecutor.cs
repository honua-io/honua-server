// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.ControlPlane;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class ImportDatasetJobExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "import.dataset";

    private const string ProvenanceDataUriPrefix = "data:application/json;base64,";

    // honua.create_import_table materializes id, geometry, properties, and created_at.
    // A later promotion adds nullable typed columns for source attributes. Publish
    // lists the key and those columns explicitly: created_at and the properties document,
    // which still holds attributes a layer hides, stay unpublished.
    private const string ImportTableGeometryColumn = "geometry";
    private const string ImportTablePrimaryKey = "id";
    private const string ImportTablePropertiesColumn = "properties";

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<ImportDatasetJobExecutor> _logger;
    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _executorOptions;

    public ImportDatasetJobExecutor(
        IServiceScopeFactory serviceScopeFactory,
        ILogger<ImportDatasetJobExecutor> logger,
        IOptionsMonitor<GeoprocessingExecutorOptions> executorOptions)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _executorOptions = executorOptions;
    }

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    private static string[] BuildPublishedImportFields(IReadOnlyList<ImportTypedColumn> typedColumns)
    {
        var fields = new List<string>(typedColumns.Count + 1) { ImportTablePrimaryKey };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ImportTablePrimaryKey,
            ImportTablePropertiesColumn
        };
        foreach (var column in typedColumns)
        {
            if (column.Name.Length > 0 && seen.Add(column.Name))
            {
                fields.Add(column.Name);
            }
        }

        return fields.ToArray();
    }

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var resolvedProcessId = GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(resolvedProcessId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(_logger, job.OperationId, resolvedProcessId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{resolvedProcessId ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        var inputs = new StepInputReader(job.Spec.Parameters);
        if (!TryReadInputs(inputs, out var request, out var inputError))
        {
            Log.InvalidInputs(_logger, job.OperationId, inputError);
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {inputError}");
        }

        var startedAt = DateTimeOffset.UtcNow;
        var warnings = new List<string>();

        // Step 1 — fetch/stage. Resolve the catalog connection and confirm the
        // staged source file exists before doing any DB work.
        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Staging source", cancellationToken).ConfigureAwait(false);

        var baseStagingRoot = Path.GetFullPath(_executorOptions.CurrentValue.ImportStagingDirectory);
        var submitterContext = JobSecurityScope.Current?.Submitter ?? job.Audit?.SubmitterSecurityContext;
        var tenantId = submitterContext?.TenantId;
        var stagingRoot = baseStagingRoot;
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            if (!IsSafeTenantDirectorySegment(tenantId))
            {
                Log.PathTraversalRejected(_logger, job.OperationId, request.SourcePath);
                return JobExecutionResult.InvalidInput(
                    $"Invalid {HandledProcessId} inputs: active tenant identifier is not valid for staging partitioning.");
            }

            // Partition staged imports by tenant so one tenant cannot read another tenant's staged files.
            stagingRoot = Path.GetFullPath(Path.Join(baseStagingRoot, tenantId));
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var resolvedSourcePath = Path.GetFullPath(request.SourcePath);
        var stagingRootWithSep = stagingRoot.EndsWith(Path.DirectorySeparatorChar)
            ? stagingRoot
            : stagingRoot + Path.DirectorySeparatorChar;
        if (!resolvedSourcePath.StartsWith(stagingRootWithSep, comparison))
        {
            Log.PathTraversalRejected(_logger, job.OperationId, request.SourcePath);
            return JobExecutionResult.InvalidInput(
                $"Invalid {HandledProcessId} inputs: source path is not within the permitted staging directory.");
        }

        if (!File.Exists(resolvedSourcePath))
        {
            // Staging may become visible late on shared storage, so a missing file keeps the retry budget.
            return JobExecutionResult.Failed(
                $"Invalid {HandledProcessId} inputs: staged source file was not found.");
        }

        if (ContainsSymlinkOrReparsePoint(resolvedSourcePath, stagingRoot, comparison))
        {
            Log.PathTraversalRejected(_logger, job.OperationId, request.SourcePath);
            return JobExecutionResult.InvalidInput(
                $"Invalid {HandledProcessId} inputs: symbolic links and reparse points are not permitted in staged import paths.");
        }

        using var scope = _serviceScopeFactory.CreateScopeForTenant(tenantId);
        var services = scope.ServiceProvider;

        var connectionResolver = services.GetService<ISecureConnectionResolver>();
        if (connectionResolver is null)
        {
            return JobExecutionResult.Failed($"{HandledProcessId} failed: secure connection resolver is not configured.");
        }

        string connectionString;
        try
        {
            using var jobScope = JobSecurityScope.Current is null && submitterContext is not null
                ? JobSecurityScope.Begin(submitterContext)
                : null;
            await EnsureConnectionScopeAsync(services, request.ConnectionRef, submitterContext?.TenantId, cancellationToken)
                .ConfigureAwait(false);
            connectionString = Guid.TryParse(request.ConnectionRef, out var connectionId)
                ? await connectionResolver.ResolveConnectionStringAsync(connectionId, cancellationToken).ConfigureAwait(false)
                : await connectionResolver.ResolveConnectionStringAsync(request.ConnectionRef, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ConnectionResolveFailed(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} failed: the target connection could not be resolved.");
        }

        var destinationDenial = await ImportDestinationAccess
            .FindDenialAsync(DestinationOf(services, submitterContext, request), cancellationToken).ConfigureAwait(false);
        if (destinationDenial is not null)
        {
            Log.DestinationDenied(_logger, job.OperationId);
            return JobExecutionResult.Failed($"{HandledProcessId} destination denied: {destinationDenial}");
        }

        if (TryResolveRasterOnlyImport(services, request) is { } rasterTarget)
        {
            return await ExecuteRasterOnlyImportAsync(
                new RasterOnlyImportContext
                {
                    Job = job,
                    Context = context,
                    Request = request,
                    SourcePath = resolvedSourcePath,
                    Target = rasterTarget,
                    StartedAt = startedAt
                },
                cancellationToken).ConfigureAwait(false);
        }

        var importService = services.GetService<IFileImportService>();
        var publishingService = services.GetService<ILayerPublishingService>();
        if (importService is null || publishingService is null)
        {
            return JobExecutionResult.Failed(
                $"{HandledProcessId} failed: import/publishing services are not configured for the active provider.");
        }

        var target = new PublicationTarget(request, services);
        var admission = new PublicationAdmission(publishingService, target);
        if (await RefuseBeforeImportAsync(admission, (connectionString, job.OperationId), cancellationToken).ConfigureAwait(false)
            is { } refusedBeforeImport)
        {
            return refusedBeforeImport;
        }

        // Step 2 + 3 — validate+chunk and import. The size guard runs
        // inside the streaming importer per feature; the executor does not
        // duplicate that logic.
        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(15, "Validating and importing source", cancellationToken).ConfigureAwait(false);
        // Fence before the overwrite import commits into the target table.
        await context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

        ImportResult importResult;
        try
        {
            // Pass the staged file by path (not an open stream): this mirrors the
            // admin upload path and keeps the import re-runnable from the staged
            // source under overwrite idempotency, which is the resume contract.
            var importRequest = new ImportRequest
            {
                LocalFilePath = resolvedSourcePath,
                TenantId = tenantId,
                FileName = request.FileName,
                TableName = request.TableName,
                TargetSchema = request.TargetSchema,
                SourceSrid = request.SourceSrid,
                TargetSrid = request.TargetSrid,
                LoadMode = ImportLoadMode.Replace,
                PublishingServiceName = target.ServiceName,
                ReplacementAdmission = admission.RequireReplacementAsync,
                SourceKind = request.SourceUrl is null ? "file" : "url",
                SourceUrl = request.SourceUrl
            };

            importResult = await importService
                .ImportFileAsync(importRequest, progress: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ImportFailed(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} failed during import: {ex.GetType().Name}.");
        }

        if (admission.ReplacementRefusal is { } replacementRefusal)
        {
            return JobExecutionResult.Failed(
                $"{HandledProcessId} was refused and the existing rows were kept: {replacementRefusal.Message}");
        }

        if (!importResult.Success)
        {
            return JobExecutionResult.Failed(
                $"{HandledProcessId} import step failed: {importResult.ErrorMessage ?? importResult.ErrorCode ?? "unknown error"}.");
        }

        warnings.AddRange(importResult.Warnings);

        var publishOutcome = await PublishAfterImportAsync(
            new PublishAfterImportContext
            {
                Job = job,
                Context = context,
                Services = services,
                ConnectionString = connectionString,
                Target = target,
                ImportResult = importResult,
                PublishingService = publishingService
            },
            cancellationToken).ConfigureAwait(false);
        if (publishOutcome.Failure is { } publishFailure)
        {
            return publishFailure;
        }

        var physicalTable = publishOutcome.PhysicalTable!;
        var publishedLayer = publishOutcome.Layer!;

        // Step 5 — raster tiling/overviews (optional). Only runs when the source
        // is a raster and a raster import service is configured.
        var tilesGenerated = 0;
        if (request.RasterLayerId is { } rasterLayerId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(78, "Tiling raster", cancellationToken).ConfigureAwait(false);

            var rasterService = services.GetService<IRasterImportService>();
            if (rasterService is null)
            {
                warnings.Add("raster tiling was requested but no raster import service is configured; skipped.");
            }
            else
            {
                var rasterFormat = rasterService.DetectFormat(request.FileName);
                if (rasterFormat is null)
                {
                    warnings.Add($"raster tiling skipped: '{request.FileName}' is not a supported raster format.");
                }
                else
                {
                    try
                    {
                        var rasterResult = await rasterService.ImportAsync(
                            new RasterImportRequest
                            {
                                LayerId = rasterLayerId,
                                Name = request.LayerName,
                                Description = request.Description,
                                FilePath = resolvedSourcePath,
                                FileName = request.FileName,
                                Format = rasterFormat.Value,
                                Srid = request.SourceSrid
                            },
                            progress: null,
                            cancellationToken).ConfigureAwait(false);

                        if (rasterResult.Success)
                        {
                            tilesGenerated = rasterResult.TilesGenerated;
                            warnings.AddRange(rasterResult.Warnings);
                        }
                        else
                        {
                            return JobExecutionResult.Failed(
                                $"{HandledProcessId} failed during raster tiling: {rasterResult.ErrorMessage ?? "unknown error"}.");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.TileFailed(_logger, job.OperationId, ex);
                        var reason = ex is RasterStorageUnavailableException ? ex.Message : ex.GetType().Name;
                        return JobExecutionResult.Failed($"{HandledProcessId} failed during raster tiling: {reason.TrimEnd('.')}.");
                    }
                }
            }
        }

        // Step 6 — extent + MVT materialization refresh. Recomputes the layer and
        // service extents from the now-typed source.
        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(88, "Refreshing extents", cancellationToken).ConfigureAwait(false);

        try
        {
            await publishingService
                .RefreshLayerExtentsAsync(connectionString, target.ServiceName, target.ConnectionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Extent refresh is a best-effort finishing step; a failure here does
            // not invalidate the imported/typed data, so surface it as a warning
            // rather than failing the whole job.
            Log.ExtentRefreshFailed(_logger, job.OperationId, ex);
            warnings.Add("extent refresh did not complete; layer extents may be stale until the next refresh.");
        }

        // Step 7 — provenance. Record the import lineage through the canonical
        // log + artifact substrate (no bespoke provenance schema).
        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(96, "Recording provenance", cancellationToken).ConfigureAwait(false);

        var completedAt = DateTimeOffset.UtcNow;
        var provenance = BuildProvenance(new ProvenanceRecord
        {
            OperationId = job.OperationId,
            Request = request,
            Format = importResult.Format.ToString(),
            ImportedTable = physicalTable,
            FeatureCount = importResult.FeatureCount,
            DetectedSrid = importResult.DetectedSrid,
            LayerId = publishedLayer.StorageLayerId,
            LayerName = publishedLayer.LayerName,
            TilesGenerated = tilesGenerated,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            Warnings = warnings,
        });

        await context.AppendLogAsync(
            new ExecutionLogEntry
            {
                Timestamp = completedAt,
                Level = ExecutionLogLevel.Info,
                Message = $"Imported '{request.FileName}' into layer {publishedLayer.StorageLayerId} "
                    + $"({importResult.FeatureCount} features, {tilesGenerated} raster tiles).",
                Phase = "Provenance",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceFile"] = request.FileName,
                    ["table"] = physicalTable,
                    ["layerId"] = publishedLayer.StorageLayerId.ToString(CultureInfo.InvariantCulture),
                    ["serviceName"] = target.ServiceName,
                    ["featureCount"] = importResult.FeatureCount.ToString(CultureInfo.InvariantCulture),
                    ["tilesGenerated"] = tilesGenerated.ToString(CultureInfo.InvariantCulture)
                }
            },
            cancellationToken).ConfigureAwait(false);

        await context.PublishArtifactAsync(provenance, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, "Import completed", cancellationToken).ConfigureAwait(false);

        return JobExecutionResult.Succeeded(warnings.Count > 0 ? warnings : null);
    }

    private static bool TryReadInputs(StepInputReader inputs, out ImportDatasetInputs request, out string error)
    {
        request = default!;

        if (!inputs.TryGetRequired("connection", out var connectionRef, out var connectionError))
        {
            error = connectionError;
            return false;
        }

        if (!inputs.TryGetRequired("sourcePath", out var sourcePath, out var sourcePathError))
        {
            error = sourcePathError;
            return false;
        }

        if (!inputs.TryGetRequired("fileName", out var fileName, out var fileNameError))
        {
            error = fileNameError;
            return false;
        }

        if (!inputs.TryGetRequired("tableName", out var tableName, out var tableNameError))
        {
            error = tableNameError;
            return false;
        }

        if (!inputs.TryGetRequired("layerName", out var layerName, out var layerNameError))
        {
            error = layerNameError;
            return false;
        }

        int? sourceSrid = null;
        if (inputs.TryGet("sourceSrid", out var sourceSridRaw)
            && int.TryParse(sourceSridRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSourceSrid))
        {
            sourceSrid = parsedSourceSrid;
        }

        int? targetSrid = null;
        if (inputs.TryGet("targetSrid", out var targetSridRaw)
            && int.TryParse(targetSridRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTargetSrid)
            && parsedTargetSrid > 0)
        {
            targetSrid = parsedTargetSrid;
        }

        int? rasterLayerId = null;
        if (inputs.TryGet("rasterLayerId", out var rasterLayerIdRaw)
            && int.TryParse(rasterLayerIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRasterLayerId)
            && parsedRasterLayerId > 0)
        {
            rasterLayerId = parsedRasterLayerId;
        }

        if (inputs.TryGet("geometryColumn", out var geometryColumn)
            && !string.IsNullOrWhiteSpace(geometryColumn)
            && !string.Equals(geometryColumn.Trim(), ImportTableGeometryColumn, StringComparison.OrdinalIgnoreCase))
        {
            error = $"geometryColumn must be '{ImportTableGeometryColumn}', the column an import stores geometry in.";
            return false;
        }

        request = new ImportDatasetInputs
        {
            ConnectionRef = connectionRef,
            SourcePath = sourcePath,
            FileName = fileName,
            TableName = tableName,
            LayerName = layerName,
            Description = inputs.TryGet("description", out var description) ? description : null,
            ServiceName = inputs.TryGet("serviceName", out var serviceName) ? serviceName : null,
            TargetSchema = inputs.TryGet("targetSchema", out var targetSchema) ? targetSchema : null,
            SourceUrl = inputs.TryGet("sourceUrl", out var sourceUrl) ? sourceUrl : null,
            SourceSrid = sourceSrid,
            TargetSrid = targetSrid,
            RasterLayerId = rasterLayerId
        };

        error = "";
        return true;
    }

    private static ImportDestination DestinationOf(
        IServiceProvider services, JobSecurityContext? submitter, ImportDatasetInputs request) => new()
        {
            Services = services,
            Submitter = submitter,
            Schema = string.IsNullOrWhiteSpace(request.TargetSchema) ? ResolveOperationalSchema(services) : request.TargetSchema.Trim(),
            TableName = request.TableName
        };

    private static string ResolveOperationalSchema(IServiceProvider services)
    {
        // Mirror PostgresSchemaConfiguration.FromConfiguration: imports default
        // to the configured operational-data schema, falling back to honua_data.
        const string defaultDataSchema = "honua_data";
        var configuration = services.GetService<IConfiguration>();
        var configured = configuration?["Database:DefaultOperationalSchema"];
        return string.IsNullOrWhiteSpace(configured) ? defaultDataSchema : configured.Trim();
    }

    private static bool IsSafeTenantDirectorySegment(string tenantId)
        => tenantId.Length is > 0 and <= 128
            && tenantId is not "." and not ".."
            && !tenantId.Contains('/')
            && !tenantId.Contains('\\')
            && !tenantId.Contains("..", StringComparison.Ordinal)
            && tenantId.All(ch => !char.IsControl(ch));

    private static bool ContainsSymlinkOrReparsePoint(string resolvedFilePath, string stagingRoot, StringComparison comparison)
    {
        var fileInfo = new FileInfo(resolvedFilePath);
        if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || fileInfo.ResolveLinkTarget(returnFinalTarget: true) is not null)
        {
            return true;
        }

        var normalizedRoot = stagingRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = fileInfo.Directory;
        while (current is not null)
        {
            var currentPath = current.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || current.ResolveLinkTarget(returnFinalTarget: true) is not null)
            {
                return true;
            }

            if (string.Equals(currentPath, normalizedRoot, comparison))
            {
                break;
            }

            current = current.Parent;
        }

        return false;
    }

    private static async Task EnsureConnectionScopeAsync(
        IServiceProvider services,
        string connectionRef,
        string? callerTenantId,
        CancellationToken cancellationToken)
    {
        var registry = services.GetService<ISecureConnectionRegistry>();
        if (registry is null)
        {
            return;
        }

        DataConnection? connection = Guid.TryParse(connectionRef, out var connectionId)
            ? await registry.GetConnectionAsync(connectionId, cancellationToken).ConfigureAwait(false)
            : await registry.GetConnectionByNameAsync(connectionRef, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return;
        }

        var connectionTenant = connection.TenantId
            ?? (connection.Properties.TryGetValue("tenantId", out var t) ? t as string : null);
        if (!string.IsNullOrWhiteSpace(connectionTenant)
            && !string.Equals(connectionTenant, callerTenantId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Connection is not accessible in the active tenant scope.");
        }
    }

    private sealed record ImportDatasetInputs
    {
        public required string ConnectionRef { get; init; }

        public required string SourcePath { get; init; }

        public required string FileName { get; init; }

        public required string TableName { get; init; }

        public required string LayerName { get; init; }

        public string? Description { get; init; }

        public string? ServiceName { get; init; }

        public string? TargetSchema { get; init; }

        public string? SourceUrl { get; init; }

        public int? SourceSrid { get; init; }

        public int? TargetSrid { get; init; }

        public int? RasterLayerId { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(9200, LogLevel.Warning,
            "Import dataset executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9207, LogLevel.Warning,
            "Import dataset executor rejected job {OperationId}: source path '{SourcePath}' is outside the permitted staging directory")]
        public static partial void PathTraversalRejected(ILogger logger, string operationId, string sourcePath);

        [LoggerMessage(9201, LogLevel.Warning,
            "Import dataset executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9202, LogLevel.Error,
            "Import dataset executor failed job {OperationId}: connection resolution failed")]
        public static partial void ConnectionResolveFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9203, LogLevel.Error,
            "Import dataset executor failed job {OperationId} during import")]
        public static partial void ImportFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9204, LogLevel.Error,
            "Import dataset executor failed job {OperationId} during flatten/publish")]
        public static partial void FlattenFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9205, LogLevel.Error,
            "Import dataset executor failed job {OperationId} during raster tiling")]
        public static partial void TileFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9206, LogLevel.Warning,
            "Import dataset executor job {OperationId}: extent refresh did not complete")]
        public static partial void ExtentRefreshFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9209, LogLevel.Warning,
            "Import dataset executor refused job {OperationId}: the submitter may not reload the destination layer")]
        public static partial void DestinationDenied(ILogger logger, string operationId);

        [LoggerMessage(9210, LogLevel.Warning,
            "Import dataset executor refused job {OperationId} before importing: the table could not be published")]
        public static partial void PublishRefusedBeforeImport(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9208, LogLevel.Error,
            "Import dataset executor job {OperationId}: a layer published from the imported table was not refreshed")]
        public static partial void SnapshotRefreshFailed(ILogger logger, string operationId, Exception exception);
    }
}
