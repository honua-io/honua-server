// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;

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
            loadMode = ParseLoadMode(inputs.GetOrDefault("loadMode", "append"));
            keyFields = ParseKeyFields(inputs.GetOrDefault("keyFields", string.Empty));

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
            denial = await AuthorizeDestinationAsync(new SinkDestination(schema, table, loadMode), cancellationToken).ConfigureAwait(false);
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

        var wkbWriter = new WKBWriter();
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
                wkbWriter.Write(feature.Geometry),
                SinkFeatureEncoder.RequireSourceSrid(feature.Geometry),
                SinkFeatureEncoder.BuildAttributesJson(feature, batchId)));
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
            return JobExecutionResult.Failed($"{HandledProcessId} load failed: {ex.Message}");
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
            SinkResultArtifact.Build(
                HandledProcessId,
                ("schema", outcome.Schema),
                ("layer", outcome.Table),
                ("loadMode", loadMode.ToString()),
                ("batchId", outcome.BatchId),
                ("committed", true),
                ("featuresWritten", outcome.FeaturesWritten),
                ("featuresRejected", rejected)),
            CancellationToken.None).ConfigureAwait(false);

        await context.ReportProgressAsync(90, "Refreshing published layers", CancellationToken.None).ConfigureAwait(false);
        var refreshed = await RefreshPublishedLayersAsync(job.OperationId, outcome).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", CancellationToken.None).ConfigureAwait(false);

        return JobExecutionResult.Succeeded(refreshed ? null : [PublishedLayersNotRefreshedWarning]) with
        {
            CompletedWithCommittedEffects = true,
        };
    }

    private async Task<bool> RefreshPublishedLayersAsync(string operationId, HonuaLayerSinkOutcome outcome)
    {
        using var scope = _serviceScopeFactory!.CreateScope();
        return await ImportedSnapshotRefresher.RefreshAsync(
            new(scope.ServiceProvider, ex => Log.PublishedLayersNotRefreshed(_logger, operationId, ex)),
            new ImportedSnapshotRefresher.ImportedTable(outcome.Schema, outcome.Table),
            CancellationToken.None).ConfigureAwait(false);
    }

    // Process.Execute does not authorize this table, so the resolved destination is checked before any DDL or DML.
    private async Task<string?> AuthorizeDestinationAsync(
        SinkDestination destination, CancellationToken cancellationToken)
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

        using var scope = _serviceScopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var metadataProvider = services.GetService<IMetadataV2GraphProvider>();
        if (metadataProvider is null)
        {
            return $"{HandledProcessId} requires the catalog metadata provider, which is not configured in this deployment.";
        }

        var principal = JobSecurityContextCapture.Restore(submitter);
        var snapshot = await metadataProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        // Resolve existing destinations to a stable catalog resource and authorize against IT,
        // rather than trusting the caller-supplied text: two different (schema, table) pairs can
        // never be treated as the same target, and the SAME pair always resolves to the SAME
        // layer for the lifetime of this check.
        if (FindExistingLayerId(snapshot, destination.Schema, destination.Table) is { } existingLayerId)
        {
            var evaluationContext = new DefaultHttpContext { RequestServices = services, User = principal };
            foreach (var operation in RequiredOperations(destination.LoadMode))
            {
                var validation = await LayerValidationHelpers.ValidateLayerLoadAccessV2Async(
                        evaluationContext, (existingLayerId, operation), cancellationToken)
                    .ConfigureAwait(false);
                if (!validation.IsValid)
                {
                    return $"loadMode '{destination.LoadMode.ToString().ToLowerInvariant()}' needs " +
                        $"{operation.ToString().ToLowerInvariant()} permission on the catalog layer bound to this destination.";
                }
            }

            return null;
        }

        // No existing catalog layer resolves to this destination: this is a request to CREATE a
        // brand-new table. Ordinary per-layer write grants say nothing about that authority — an
        // editor of layer A must not be able to conjure layer B into existence in any schema the
        // Postgres role can reach — so creation is governed separately and requires an
        // administrative role.
        var rbacOptions = services.GetService<IOptions<RbacOptions>>()?.Value ?? new RbacOptions();
        return RbacRoleClaims.IsAdmin(principal, rbacOptions, services)
            ? null
            : $"creating a new {HandledProcessId} destination requires an administrative role; target an " +
              "existing authorized catalog layer instead, or have an administrator create it first.";
    }

    private sealed record SinkDestination(string Schema, string Table, HonuaLayerLoadMode LoadMode);

    // An upsert deletes every row that matches an incoming key before it inserts, so it needs delete as well as update.
    private static AuthorizationOperation[] RequiredOperations(HonuaLayerLoadMode loadMode) => loadMode switch
    {
        HonuaLayerLoadMode.Append => [AuthorizationOperation.Insert],
        HonuaLayerLoadMode.Replace => [AuthorizationOperation.Insert, AuthorizationOperation.Delete],
        _ => [AuthorizationOperation.Insert, AuthorizationOperation.Update, AuthorizationOperation.Delete],
    };

    internal static int? FindExistingLayerId(MetadataV2GraphSnapshot snapshot, string schema, string table)
    {
        foreach (var binding in snapshot.Graph.StorageBindings)
        {
            if (binding.StorageType != MetadataV2StorageType.RelationalTable || binding.StorageLayerId is not { } layerId)
            {
                continue;
            }

            if (!snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
            {
                continue;
            }

            FeatureStorageMapping mapping;
            try
            {
                mapping = FeatureStorageMapping.FromMetadata(resource, binding);
            }
            catch (InvalidOperationException)
            {
                // Not usable as relational feature storage (validation failure inside
                // FromMetadata) — cannot be the destination's existing layer.
                continue;
            }

            var mappedSchema = string.IsNullOrEmpty(mapping.SchemaName) ? "public" : mapping.SchemaName;
            if (string.Equals(mappedSchema, schema, StringComparison.Ordinal)
                && string.Equals(mapping.TableName, table, StringComparison.Ordinal))
            {
                return layerId;
            }
        }

        return null;
    }

    private static HonuaLayerLoadMode ParseLoadMode(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "append" => HonuaLayerLoadMode.Append,
        "replace" => HonuaLayerLoadMode.Replace,
        "upsert" => HonuaLayerLoadMode.Upsert,
        _ => throw new TransformInputException($"loadMode '{raw}' is invalid; expected append, replace, or upsert.")
    };

    private static List<string> ParseKeyFields(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keys = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            // Key fields are interpolated into JSONB accessors in the sink; validate them.
            keys.Add(SinkFeatureEncoder.Identifier(part));
        }

        return keys;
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
