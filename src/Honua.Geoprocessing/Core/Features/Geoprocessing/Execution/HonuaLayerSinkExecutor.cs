// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class HonuaLayerSinkExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "sink.honua-layer";

    private const string PublishedLayersNotRefreshedWarning =
        "The features were loaded, but a layer published from this table was not refreshed, so its extent and tiles "
        + "may still show the previous data. Refresh the layer to retry.";

    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly IHonuaLayerSink? _sink;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly ILogger<HonuaLayerSinkExecutor> _logger;

    public HonuaLayerSinkExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger<HonuaLayerSinkExecutor> logger,
        IHonuaLayerSink? sink = null,
        IServiceScopeFactory? serviceScopeFactory = null)
    {
        _options = options;
        _logger = logger;
        _serviceScopeFactory = serviceScopeFactory;
        _sink = sink;
    }

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var resolved = GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(resolved, HandledProcessId, StringComparison.Ordinal))
        {
            return JobExecutionResult.Failed(
                $"Process id '{resolved ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        // Fail closed in lean deployments: the catalog-layer capability is registered only
        // when the catalog database is present. Surface a clear, actionable message instead
        // of a generic provider error.
        if (_sink is null)
        {
            Log.SinkUnavailable(_logger, job.OperationId);
            return JobExecutionResult.Failed(
                $"The {HandledProcessId} sink is unavailable in this deployment: it requires a Honua catalog " +
                "database, which is not configured here. Use sink.external-postgis or a file sink instead.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(10, "Parsing honua-layer sink inputs", cancellationToken).ConfigureAwait(false);

        var inputs = new StepInputReader(job.Spec.Parameters);
        if (!inputs.TryGetRequired("input", out var inputUri, out var inputError))
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {inputError}");
        }

        // Accept both the inline back-compat data URI and a spilled honua-feature-stream
        // reference: FeatureCollectionArtifact.TryParseDataUri alone would reject
        // any transform output that crosses FeatureStreamPublisher's inline threshold, so a
        // workflow's success would depend on its dataset size relative to that threshold rather
        // than on its content. OutputRootDirectory rejects a stream reference whose backing
        // path was injected outside the geoprocessing sandbox.
        if (!FeatureStreamArtifact.TryOpenRead(
                inputUri, out var parseError, out var source, _options.CurrentValue.MaxArtifactBytes,
                _options.CurrentValue.OutputRootDirectory, context))
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: 'input' {parseError}");
        }

        string schema;
        string table;
        string? geometryColumn;
        int? targetSrid;
        HonuaLayerLoadMode loadMode;
        List<string> keyFields;
        try
        {
            schema = SinkFeatureEncoder.Identifier(inputs.GetOrDefault("schema", "public"));
            table = SinkFeatureEncoder.Identifier(inputs.Require("layer"));
            geometryColumn = inputs.TryGet("geometryColumn", out var requestedGeometryColumn)
                ? SinkFeatureEncoder.Identifier(requestedGeometryColumn!)
                : null;
            targetSrid = inputs.OptionalSrid("targetSrid");
            loadMode = HonuaLayerSinkAccess.ParseLoadMode(inputs.GetOrDefault("loadMode", "append"));
            keyFields = HonuaLayerSinkAccess.ParseKeyFields(inputs.GetOrDefault("keyFields", string.Empty));

            if (loadMode == HonuaLayerLoadMode.Upsert && keyFields.Count == 0)
            {
                throw new TransformInputException("loadMode 'upsert' requires a non-empty 'keyFields' list.");
            }
        }
        catch (TransformInputException ex)
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {ex.PublicMessage}");
        }

        var batchId = inputs.GetOrDefault("batchId", job.OperationId);

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(20, "Authorizing sink destination", cancellationToken).ConfigureAwait(false);

        string? denial;
        try
        {
            denial = await AuthorizeDestinationAsync(new HonuaLayerSinkDestination(schema, table, loadMode), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fail closed on an unexpected authorization-pipeline failure rather than let it
            // propagate as a crashed worker or (worse) fall through to an unauthorized load.
            Log.DestinationAuthorizationFailed(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} destination authorization failed: {ex.GetType().Name}.");
        }

        if (denial is not null)
        {
            Log.DestinationAuthorizationDenied(_logger, job.OperationId, schema, table);
            return JobExecutionResult.Failed($"{HandledProcessId} destination denied: {denial}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(40, "Encoding features", cancellationToken).ConfigureAwait(false);

        var rows = new List<HonuaLayerSinkRow>();
        long rejected = 0;
        var maxFeatures = _options.CurrentValue.MaxSinkFeatureCount;
        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Geometry is null)
            {
                rejected++;
                continue;
            }

            if (rows.Count >= maxFeatures)
            {
                // A spilled stream is deliberately unbounded end-to-end, but this sink still
                // loads through a single transactional batch (by design it is not a
                // distributed data engine). Fail closed with a clear, actionable message
                // instead of growing the in-memory row buffer without limit.
                return JobExecutionResult.InvalidInput(
                    $"Invalid {HandledProcessId} inputs: 'input' exceeds the configured limit of " +
                    $"{maxFeatures} features for a single honua-layer sink load.");
            }

            rows.Add(new HonuaLayerSinkRow(
                SinkFeatureEncoder.WriteWkb(feature.Geometry),
                SinkFeatureEncoder.RequireSourceSrid(feature.Geometry),
                SinkFeatureEncoder.BuildAttributesJson(feature, batchId)));
        }

        if (loadMode == HonuaLayerLoadMode.Replace && rows.Count == 0 && rejected > 0)
        {
            return JobExecutionResult.Failed(
                $"{HandledProcessId} replace refused: all {rejected} input feature(s) had no geometry; existing layer rows were left unchanged.");
        }

        await context.ReportProgressAsync(70, "Loading into catalog layer", cancellationToken).ConfigureAwait(false);

        // Fence stale attempts at the write boundary: a queue lease or
        // artifact-publication fence alone cannot undo a row already committed to the
        // catalog, so re-check ownership immediately before the transactional write.
        await context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

        HonuaLayerSinkOutcome outcome;
        try
        {
            outcome = await _sink.LoadAsync(
                new HonuaLayerSinkRequest(schema, table, geometryColumn, targetSrid, loadMode, batchId, keyFields),
                rows,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HonuaLayerSinkTargetRefusedException ex)
        {
            Log.SinkLoadFailed(_logger, job.OperationId, ex);
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {ex.Message}");
        }
        catch (HonuaLayerSinkRejectedException ex)
        {
            Log.SinkLoadFailed(_logger, job.OperationId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} load failed: {ex.Message}{DescribeRejected(rejected)}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally broad: this is the job's top-level sink-load boundary — any
            // failure must become a Failed job result (not a crashed worker), and the full
            // exception is logged while only the exception type name reaches the result.
            Log.SinkLoadFailed(_logger, job.OperationId, ex);
            // The sink load is transactional, so a failure left the catalog table unchanged.
            return JobExecutionResult.Failed($"{HandledProcessId} load failed: {ex.GetType().Name}.");
        }

        // The sink's transaction (including its commit receipt) has already committed by the
        // time LoadAsync returns successfully — the effect is real and durable regardless of
        // what the cancellation token does next. Publish/report with CancellationToken.None
        // from here so a cancellation racing in during this narrow window cannot make the job
        // falsely report Cancelled (implying no effect / safe to discard) over data that was
        // actually written: a cancellation never claims to roll back committed data.
        await context.RecordCommittedEffectAsync(
            SinkResultArtifact.Build(HandledProcessId, ReceiptMembers(outcome, loadMode, rejected)),
            CancellationToken.None).ConfigureAwait(false);

        await context.ReportProgressAsync(90, "Refreshing published layers", CancellationToken.None).ConfigureAwait(false);
        var refreshed = await RefreshPublishedLayersAsync(job.OperationId, outcome).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", CancellationToken.None).ConfigureAwait(false);

        List<string> warnings = outcome.Replayed ? [SinkBatchReplay.Warning(outcome.BatchId)] : [];
        warnings.AddRange(outcome.Warnings);
        if (!refreshed)
        {
            warnings.Add(PublishedLayersNotRefreshedWarning);
        }

        return JobExecutionResult.Succeeded(warnings) with
        {
            CompletedWithCommittedEffects = true,
        };
    }

    private static string DescribeRejected(long rejected)
        => rejected == 0 ? string.Empty : $" {rejected} feature(s) without a geometry were rejected.";

    private static (string Name, object Value)[] ReceiptMembers(HonuaLayerSinkOutcome outcome, HonuaLayerLoadMode loadMode, long rejected)
    {
        (string Name, object Value)[] load =
        [
            ("schema", outcome.Schema),
            ("layer", outcome.Table),
            ("loadMode", loadMode.ToString()),
            ("batchId", outcome.BatchId),
            ("committed", true),
            ("featuresWritten", outcome.FeaturesWritten),
            ("featuresRejected", rejected),
        ];
        return outcome.Replayed ? SinkBatchReplay.MarkReceipt(load) : load;
    }

    private async Task<bool> RefreshPublishedLayersAsync(string operationId, HonuaLayerSinkOutcome outcome)
    {
        using var scope = _serviceScopeFactory!.CreateScopeForTenant(JobSecurityScope.Current?.Submitter?.TenantId);
        return await ImportedSnapshotRefresher.RefreshAsync(
            new(scope.ServiceProvider, ex => Log.PublishedLayersNotRefreshed(_logger, operationId, ex)),
            new ImportedSnapshotRefresher.ImportedTable(outcome.Schema, outcome.Table),
            CancellationToken.None).ConfigureAwait(false);
    }

    // Process.Execute does not authorize this table, so the resolved destination is checked before any DDL or DML.
    private async Task<string?> AuthorizeDestinationAsync(
        HonuaLayerSinkDestination destination, CancellationToken cancellationToken)
    {
        if (_serviceScopeFactory is null)
        {
            return "the destination could not be authorized: no authorization scope is available in this deployment.";
        }

        // Mirrors source.honua-layer's fail-closed contract: a job with no
        // captured submitter cannot be constrained to anyone, so it must be refused rather than
        // writing under an unconstrained identity.
        var submitter = JobSecurityScope.Current?.Submitter;
        if (submitter is null)
        {
            return "this job carries no submitter security context, so its sink destination cannot be authorized.";
        }

        using var scope = _serviceScopeFactory.CreateScopeForTenant(submitter.TenantId);
        var principal = JobSecurityContextCapture.Restore(submitter);
        return await HonuaLayerSinkAccess.FindDenialAsync(
            new HonuaLayerSinkAccessRequest
            {
                Services = scope.ServiceProvider,
                Principal = principal,
                Destination = destination
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static partial class Log
    {
        [LoggerMessage(9270, LogLevel.Warning,
            "honua-layer sink refused job {OperationId}: catalog sink capability is not registered in this deployment")]
        public static partial void SinkUnavailable(ILogger logger, string operationId);

        [LoggerMessage(9271, LogLevel.Error,
            "honua-layer sink failed job {OperationId} during catalog load")]
        public static partial void SinkLoadFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9272, LogLevel.Warning,
            "honua-layer sink refused job {OperationId}: destination '{Schema}.{Table}' was not authorized for the submitting principal")]
        public static partial void DestinationAuthorizationDenied(ILogger logger, string operationId, string schema, string table);

        [LoggerMessage(9273, LogLevel.Error,
            "honua-layer sink failed job {OperationId} while authorizing the sink destination")]
        public static partial void DestinationAuthorizationFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9269, LogLevel.Error,
            "honua-layer sink job {OperationId} loaded its features, but a layer published from the destination was not refreshed")]
        public static partial void PublishedLayersNotRefreshed(ILogger logger, string operationId, Exception exception);
    }
}
