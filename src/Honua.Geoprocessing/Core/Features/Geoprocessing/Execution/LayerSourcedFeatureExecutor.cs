// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal abstract partial class LayerSourcedFeatureExecutor : IProcessExecutor
{
    private protected const string HonuaLayerSourceId = "source.honua-layer";

    private protected const long MinSerializedBytesPerVertex = 5;

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger _logger;
    private IReadOnlySet<string>? _processIds;

    private protected LayerSourcedFeatureExecutor(
        IServiceScopeFactory serviceScopeFactory,
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger logger,
        IOptions<LimitsOptions>? limitsOptions = null)
    {
        _serviceScopeFactory = serviceScopeFactory;
        Options = options;
        _logger = logger;
        // Reuse the SAME canonical admission limits the synchronous SpatialAnalytics/
        // DataEnrichment request handlers already enforce (AnalyticsLimits.MaxInputFeatures)
        // and the same per-geometry vertex ceiling FeatureServer edits enforce
        // (GeometryLimits.MaxVerticesPerGeometry), rather than inventing a GP-local budget:
        // a dispatched layer-sourced job and its synchronous sibling now fail at
        // the same admission point instead of the job path materializing what the
        // synchronous path would have already refused.
        Limits = limitsOptions?.Value ?? new LimitsOptions();
    }

    protected abstract string ProcessId { get; }

    private protected IOptionsMonitor<GeoprocessingExecutorOptions> Options { get; }

    private protected LimitsOptions Limits { get; }

    public IReadOnlySet<string> ProcessIds =>
        _processIds ??= new HashSet<string>(StringComparer.Ordinal) { ProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seconds = Options.CurrentValue.MaxLayerExecutionSeconds;
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            return await ExecuteCoreAsync(job, context, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return LayerComputationBudget.Refusal(
                $"{ProcessId} exceeded Geoprocessing:Executors:MaxLayerExecutionSeconds={seconds}; " +
                "narrow the selection or simplify the input, then resubmit.");
        }
    }

    private async Task<JobExecutionResult> ExecuteCoreAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var resolved = GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(resolved, ProcessId, StringComparison.Ordinal))
        {
            return JobExecutionResult.Failed(
                $"Process id '{resolved ?? "<none>"}' is not handled by the {ProcessId} executor.");
        }

        var inputs = new StepInputReader(job.Spec.Parameters);

        DagSourceRequest request;
        try
        {
            request = BuildSourceRequest(inputs);
        }
        catch (TransformInputException ex)
        {
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.PublicMessage}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, $"Resolving {ProcessId} source layer", cancellationToken).ConfigureAwait(false);

        using var scope = _serviceScopeFactory.CreateScope();
        var source = ResolveHonuaLayerSource(scope.ServiceProvider);
        if (source is null)
        {
            Log.SourceUnavailable(_logger, job.OperationId, ProcessId);
            return JobExecutionResult.Failed(
                $"The {ProcessId} process is unavailable in this deployment: it reads a Honua catalog layer " +
                $"through the {HonuaLayerSourceId} connector, which is not configured here.");
        }

        try
        {
            await ValidateFieldsAsync(scope.ServiceProvider, inputs, request, cancellationToken).ConfigureAwait(false);
        }
        catch (TransformInputException ex)
        {
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.PublicMessage}");
        }
        catch (DagSourceSelectionException ex)
        {
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(20, $"Streaming layer features for {ProcessId}", cancellationToken).ConfigureAwait(false);

        List<IFeature> features;
        try
        {
            // Bound the target layer read by the same canonical admission limits the
            // synchronous analytics/enrichment handlers already enforce: the read
            // fails closed WHILE STREAMING on the first oversized feature count or
            // oversized single geometry, instead of materializing, computing, and
            // serializing an unbounded input before MaxArtifactBytes is ever checked.
            features = await ReadLayerAsync(
                    source,
                    request,
                    cancellationToken,
                    Limits.Analytics.MaxInputFeatures,
                    $"layer {request.LayerId}",
                    Limits.Geometry.MaxVerticesPerGeometry,
                    Limits.Geometry.MaxGeometrySize,
                    Limits.Analytics.MaxInputBytes,
                    Options.CurrentValue.MaxLayerVertices)
                .ConfigureAwait(false);
        }
        catch (TransformInputException ex)
        {
            // The feature/vertex-count budgets surface here with concrete remedies (narrow
            // where/bbox, raise the configured limit), so the message must reach the caller
            // verbatim rather than collapsing to a bare exception type name.
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.PublicMessage}");
        }
        catch (DagSourceSelectionException ex)
        {
            // A geometry/time selector the canonical translator rejected (or could not
            // evaluate in this deployment): caller-facing, so surface it verbatim.
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.Message}");
        }
        catch (SourceSchemaDriftException ex)
        {
            return RefuseDriftedSource(job, ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally broad: any source-read failure must become a Failed job
            // result rather than crash the worker; the full exception is logged and
            // only the exception type name reaches the result.
            Log.SourceReadFailed(_logger, job.OperationId, ProcessId, ex);
            return JobExecutionResult.Failed($"{ProcessId} failed reading the source layer: {ex.GetType().Name}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(55, $"Applying {ProcessId}", cancellationToken).ConfigureAwait(false);

        List<IFeature> output;
        try
        {
            output = await ApplyCoreAsync(new LayerOpContext(features, source, scope.ServiceProvider, request), inputs, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TransformInputException ex)
        {
            return LayerComputationBudget.Refusal($"Invalid {ProcessId} inputs: {ex.PublicMessage}");
        }
        catch (SourceSchemaDriftException ex)
        {
            return RefuseDriftedSource(job, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ComputationFailed(_logger, job.OperationId, ProcessId, ex);
            return JobExecutionResult.Failed($"{ProcessId} computation failed: {ex.GetType().Name}.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Refuse before encoding when even the smallest coordinate representation cannot
        // fit. The streaming writer then charges attributes and actual ordinate widths
        // before each bounded write, without a second JSON document.
        var maxBytes = Options.CurrentValue.MaxArtifactBytes;
        var outputVertices = output.Sum(feature => (long)(feature.Geometry?.NumPoints ?? 0));
        if (outputVertices * MinSerializedBytesPerVertex > maxBytes)
        {
            await context.ReportProgressAsync(80, $"{ProcessId} stopped: output exceeds the artifact budget", cancellationToken)
                .ConfigureAwait(false);
            return LayerComputationBudget.Refusal(
                $"{ProcessId} output has {outputVertices} vertices across {output.Count} features, which needs at least " +
                $"{outputVertices * MinSerializedBytesPerVertex} bytes once serialized and exceeds the configured " +
                $"MaxArtifactBytes={maxBytes}; stopped before serialization. Narrow the selection (where/objectIds/geometry/time), " +
                "simplify the input, or raise Geoprocessing:Executors:MaxArtifactBytes, then resubmit.");
        }

        await context.ReportProgressAsync(80, $"Encoding {ProcessId} artifact", cancellationToken).ConfigureAwait(false);

        byte[] payload;
        try
        {
            payload = BoundedArtifactWriter.WriteFeatureCollection(output, ProcessId, maxBytes, cancellationToken,
                request.OutputSrid is { } outputSrid ? [("srid", outputSrid)] : null);
        }
        catch (TransformInputException ex)
        {
            return LayerComputationBudget.Refusal($"{ProcessId} {ex.PublicMessage}");
        }

        var artifactUri = FeatureCollectionArtifact.BuildDataUri(payload);

        cancellationToken.ThrowIfCancellationRequested();
        await context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{ProcessId} completed ({output.Count} features)", cancellationToken)
            .ConfigureAwait(false);

        return JobExecutionResult.Succeeded();
    }

    protected virtual List<IFeature> Apply(
        List<IFeature> source,
        StepInputReader inputs,
        CancellationToken cancellationToken)
        => throw new NotSupportedException(
            $"{GetType().Name} must override {nameof(Apply)} or {nameof(ApplyCoreAsync)}.");

    private protected virtual Task<List<IFeature>> ApplyCoreAsync(
        LayerOpContext context,
        StepInputReader inputs,
        CancellationToken cancellationToken)
        => Task.FromResult(Apply(context.Features, inputs, cancellationToken));

    private protected readonly struct LayerOpContext
    {
        public LayerOpContext(List<IFeature> features, IDagFeatureSource layerSource, IServiceProvider services, DagSourceRequest request)
        {
            Features = features;
            LayerSource = layerSource;
            Services = services;
            Request = request;
        }

        public List<IFeature> Features { get; }

        public IDagFeatureSource LayerSource { get; }

        public IServiceProvider Services { get; }

        public DagSourceRequest Request { get; }
    }

    // The message is written for clients: it names the layer, the lost columns and the remedy. Retrying cannot help.
    private JobExecutionResult RefuseDriftedSource(ExecutionJobRecord job, SourceSchemaDriftException drift)
    {
        Log.SourceReadFailed(_logger, job.OperationId, ProcessId, drift);
        return LayerComputationBudget.Refusal(drift.Message);
    }

    // Size is charged before the geometry is parsed so an oversized feature is never materialized past its budget.
    internal static async Task<List<IFeature>> ReadLayerAsync(
        IDagFeatureSource source,
        DagSourceRequest request,
        CancellationToken cancellationToken,
        int? maxFeatures = null,
        string? limitLabel = null,
        int? maxVerticesPerGeometry = null,
        long? maxGeometryBytes = null,
        long? maxInputBytes = null,
        int? maxTotalVertices = null)
    {
        var geoJsonReader = GeoJsonArtifactCodec.CreateReader(request.OutputSrid ?? 0);
        var features = new List<IFeature>();
        long inputBytes = 0;
        long totalVertices = 0;
        await foreach (var sourceFeature in source.ReadAsync(request, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Bounded admission: fail fast WHILE streaming rather than materializing an
            // unbounded layer and only discovering the size after the whole feature set,
            // the output set, and the serialized artifact have been allocated.
            if (maxFeatures is { } cap && features.Count >= cap)
            {
                throw new TransformInputException(
                    $"{limitLabel ?? "layer"} exceeds the configured limit of {cap} features; "
                    + "narrow the selection (where/bbox) or raise the limit.");
            }

            long geometryBytes = sourceFeature.GeometryGeoJson is { } geometryJson ? Encoding.UTF8.GetByteCount(geometryJson) : 0;
            if (maxGeometryBytes is { } geometryCap && geometryBytes > geometryCap)
            {
                throw new TransformInputException(
                    $"{limitLabel ?? "layer"} contains a geometry of {geometryBytes} serialized bytes, exceeding the "
                    + $"configured limit of {geometryCap} bytes (Limits:Geometry:MaxGeometrySize); simplify the source "
                    + "geometry or raise the limit.");
            }

            inputBytes += geometryBytes + EstimateAttributeBytes(sourceFeature.Attributes, maxInputBytes ?? long.MaxValue);
            if (maxInputBytes is { } inputCap && inputBytes > inputCap)
            {
                throw new TransformInputException(
                    $"{limitLabel ?? "layer"} exceeds the configured input budget of {inputCap} bytes "
                    + $"(Limits:Analytics:MaxInputBytes) at feature {features.Count + 1}; narrow the selection "
                    + "(where/objectIds/geometry/time) or raise the limit.");
            }

            var feature = ToNtsFeature(sourceFeature, geoJsonReader);

            if (maxVerticesPerGeometry is { } vertexCap
                && feature.Geometry is { } geometry
                && geometry.NumPoints > vertexCap)
            {
                throw new TransformInputException(
                    $"{limitLabel ?? "layer"} contains a geometry with {geometry.NumPoints} vertices, "
                    + $"exceeding the configured limit of {vertexCap}; simplify the source geometry or "
                    + "raise the limit.");
            }

            totalVertices += feature.Geometry?.NumPoints ?? 0;
            if (maxTotalVertices is { } totalCap && totalVertices > totalCap)
            {
                throw new TransformInputException(
                    $"{limitLabel ?? "layer"} exceeds Geoprocessing:Executors:MaxLayerVertices={totalCap} " +
                    "while streaming; narrow the selection or simplify the input, then resubmit.");
            }

            features.Add(feature);
        }

        return features;
    }

    private static long EstimateAttributeBytes(IEnumerable<KeyValuePair<string, object?>> attributes, long budget)
    {
        long bytes = 0;
        foreach (var (key, value) in attributes)
        {
            bytes += Encoding.UTF8.GetByteCount(key);
            ChargeValue(value, ref bytes, budget, 0);
            if (bytes > budget)
            {
                break;
            }
        }

        return bytes;
    }

    private static void ChargeValue(object? value, ref long bytes, long budget, int depth)
    {
        if (bytes > budget)
        {
            return;
        }

        if (depth > 32)
        {
            throw new TransformInputException("attribute nesting exceeds the supported depth of 32; flatten the attributes, then resubmit.");
        }

        switch (value)
        {
            case null:
                bytes += 4;
                break;
            case string text:
                bytes += Encoding.UTF8.GetByteCount(text) + 2L;
                break;
            case byte[] blob:
                bytes += blob.LongLength;
                break;
            case System.Text.Json.JsonElement json:
                bytes += 8;
                if (json.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var item in json.EnumerateArray())
                    {
                        ChargeValue(item, ref bytes, budget, depth + 1);
                        if (bytes > budget) { break; }
                    }
                }
                else if (json.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var property in json.EnumerateObject())
                    {
                        bytes += Encoding.UTF8.GetByteCount(property.Name);
                        ChargeValue(property.Value, ref bytes, budget, depth + 1);
                        if (bytes > budget) { break; }
                    }
                }
                else if (json.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    ChargeValue(json.GetString(), ref bytes, budget, depth + 1);
                }
                else
                {
                    bytes += json.GetRawText().Length;
                }
                break;
            case IEnumerable<KeyValuePair<string, object?>> map:
                bytes += 8;
                foreach (var (key, item) in map)
                {
                    bytes += Encoding.UTF8.GetByteCount(key);
                    ChargeValue(item, ref bytes, budget, depth + 1);
                    if (bytes > budget) { break; }
                }
                break;
            case System.Collections.IDictionary dictionary:
                bytes += 8;
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    ChargeValue(entry.Key, ref bytes, budget, depth + 1);
                    ChargeValue(entry.Value, ref bytes, budget, depth + 1);
                    if (bytes > budget) { break; }
                }
                break;
            case System.Collections.IEnumerable items:
                bytes += 8;
                foreach (var item in items)
                {
                    ChargeValue(item, ref bytes, budget, depth + 1);
                    if (bytes > budget) { break; }
                }
                break;
            default:
                bytes += 32;
                break;
        }
    }

    private protected static int RequireLayerId(StepInputReader inputs, string key)
    {
        if (!inputs.TryGet(key, out var raw)
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value < 0)
        {
            throw new TransformInputException(
                $"missing or invalid required input '{key}'; expected a non-negative integer.");
        }

        return value;
    }

    protected virtual DagSourceRequest CustomizeRequest(DagSourceRequest request, StepInputReader inputs)
        => request;

    // The esriGeometryType vocabulary the canonical GeoServices geometry parser accepts, and
    // the distance-based relationships the analytics surface rejects (ProcessPlanValidator and
    // AnalyticsFeatureQueryFactory apply the same rules). Checked here only so a malformed
    // selector fails before any layer read; the canonical translator stays authoritative.
    private static readonly HashSet<string> KnownGeometryTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "esriGeometryPoint", "esriGeometryMultipoint", "esriGeometryPolyline", "esriGeometryPolygon", "esriGeometryEnvelope",
    };

    private static readonly HashSet<string> DistanceSpatialRelationships = new(StringComparer.OrdinalIgnoreCase)
    {
        "withinDistance", "beyondDistance",
    };

    private DagSourceRequest BuildSourceRequest(StepInputReader inputs)
    {
        // The catalog advertises objectIds / geometry+geometryType+inSR+spatialRel /
        // time+timeRelation on every op that includes SharedAnalyticsFilterParameters
        // (analytics.buffer-aggregate, analytics.spatial-join, generalization.dissolve,
        // generalization.simplify-layer). Every selector is propagated verbatim to
        // source.honua-layer, which interprets geometry/time through the SAME canonical
        // translation the synchronous analytics endpoints use (ILayerSelectionFilterTranslator)
        // and fails closed when it cannot — never a connector-local approximation.
        var bbox = ReadNonBlank(inputs, "bbox");
        var geometry = ReadNonBlank(inputs, "geometry");
        if (bbox is not null && geometry is not null)
        {
            throw new TransformInputException("supply either 'bbox' or 'geometry', not both.");
        }

        var geometryType = ReadNonBlank(inputs, "geometryType");
        var spatialRel = ReadNonBlank(inputs, "spatialRel");
        if (geometry is not null)
        {
            if (geometryType is not null && !KnownGeometryTypes.Contains(geometryType.Trim()))
            {
                throw new TransformInputException(
                    $"'geometryType' '{geometryType}' is not supported (supported: esriGeometryPoint, " +
                    "esriGeometryMultipoint, esriGeometryPolyline, esriGeometryPolygon, esriGeometryEnvelope).");
            }

            if (spatialRel is not null && DistanceSpatialRelationships.Contains(spatialRel.Trim()))
            {
                throw new TransformInputException(
                    $"'spatialRel' '{spatialRel}' is distance-based, which the analytics operations do not support; " +
                    "use the operation-specific 'distance' parameter or apply the predicate through 'where' instead.");
            }
        }

        var time = ReadNonBlank(inputs, "time");
        var request = new DagSourceRequest
        {
            LayerId = RequireLayerId(inputs, "layerId"),
            Where = inputs.TryGet("where", out var where) ? where : null,
            Bbox = bbox,
            ObjectIds = ResolveObjectIds(inputs),
            Geometry = geometry,
            GeometryType = geometry is null ? null : geometryType,
            InSr = geometry is null ? null : ReadNonBlank(inputs, "inSR"),
            SpatialRel = geometry is null ? null : spatialRel,
            Time = time,
            TimeRelation = time is null ? null : ReadNonBlank(inputs, "timeRelation"),
            OutFields = inputs.TryGet("outFields", out var outFields) ? outFields : null,
            OutputSrid = TryGetPositiveInt(inputs, "outSrid"),
            Since = inputs.TryGet("since", out var since) ? since : null,
            WatermarkField = inputs.TryGet("watermarkField", out var watermarkField) ? watermarkField : null,
        };

        return CustomizeRequest(request, inputs);
    }

    private protected static string? ReadNonBlank(StepInputReader inputs, string key)
        => inputs.TryGet(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw : null;

    private protected virtual int? ResolveFieldLayerId(StepInputReader inputs, DagSourceRequest request)
        => request.LayerId;

    private protected virtual IEnumerable<(string Parameter, string Field)> ReadFieldReferences(StepInputReader inputs)
        => StatisticsSupport.ParseOutStatistics(inputs.GetOrDefault("outStatistics", string.Empty))
            .Select(spec => ("outStatistics", spec.Field));

    private async Task ValidateFieldsAsync(
        IServiceProvider services,
        StepInputReader inputs,
        DagSourceRequest request,
        CancellationToken cancellationToken)
    {
        var references = ReadFieldReferences(inputs).Where(reference => reference.Field.Length > 0).Distinct().ToArray();
        if (references.Length == 0)
        {
            return;
        }
        if (ResolveFieldLayerId(inputs, request) is not { } layerId)
        {
            return;
        }

        var metadata = services.GetService<IMetadataV2GraphProvider>();
        var snapshot = metadata is null ? null : await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = snapshot is null ? null : LayerDefinitionFilterScope.ResolveJobInputDataset(snapshot, layerId);
        if (resource is null || resource.SchemaFields.Count == 0)
        {
            if (references.Any(reference => reference.Parameter == "carryFields"))
            {
                throw new TransformInputException($"'carryFields' requires a known schema for layer {layerId}.");
            }

            return;
        }

        var primaryId = resource.FindPrimaryIdField()?.Name;
        foreach (var (parameter, field) in references)
        {
            if (string.Equals(field, primaryId, StringComparison.Ordinal)
                || resource.SchemaFields.Any(schemaField => string.Equals(schemaField.Name, field, StringComparison.Ordinal)))
            {
                continue;
            }

            var caseMatch = resource.SchemaFields
                .FirstOrDefault(schemaField => string.Equals(schemaField.Name, field, StringComparison.OrdinalIgnoreCase));
            throw new TransformInputException(
                $"'{parameter}' references field '{field}', which is not a field of layer {layerId}"
                + (caseMatch is null ? "." : $"; did you mean '{caseMatch.Name}'?"));
        }
    }

    private static string? ResolveObjectIds(StepInputReader inputs)
    {
        if (!inputs.TryGet("objectIds", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        foreach (var token in raw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                throw new TransformInputException(
                    $"'objectIds' must be a comma-separated list of integer feature identifiers; " +
                    $"'{token}' is not valid.");
            }
        }

        return raw;
    }

    private static IDagFeatureSource? ResolveHonuaLayerSource(IServiceProvider services) =>
        services.GetServices<IDagFeatureSource>()
            .FirstOrDefault(candidate => string.Equals(candidate.SourceId, HonuaLayerSourceId, StringComparison.Ordinal));

    internal static Feature ToNtsFeature(DagSourceFeature sourceFeature, GeoJsonArtifactReader reader)
    {
        NtsGeometry? geometry = null;
        if (!string.IsNullOrWhiteSpace(sourceFeature.GeometryGeoJson))
        {
            var geometryReader = sourceFeature.Srid is > 0 and var sourceSrid && sourceSrid != reader.Srid
                ? GeoJsonArtifactCodec.CreateReader(sourceSrid)
                : reader;
            try
            {
                geometry = geometryReader.Read<NtsGeometry>(sourceFeature.GeometryGeoJson);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or FormatException)
            {
                throw new TransformInputException("layer feature contains invalid GeoJSON geometry.", ex);
            }
        }

        var attributes = new AttributesTable();
        foreach (var (key, value) in sourceFeature.Attributes)
        {
            if (!attributes.Exists(key))
            {
                attributes.Add(key, value);
            }
        }

        return new Feature(geometry, attributes);
    }

    private protected static int? TryGetPositiveInt(StepInputReader inputs, string name)
        => inputs.TryGet(name, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0
            ? value
            : null;

    private static partial class Log
    {
        [LoggerMessage(9300, LogLevel.Warning,
            "Layer-sourced executor refused job {OperationId} for {ProcessId}: no source.honua-layer connector is registered")]
        public static partial void SourceUnavailable(ILogger logger, string operationId, string processId);

        [LoggerMessage(9301, LogLevel.Error,
            "Layer-sourced executor failed job {OperationId} during {ProcessId} layer read")]
        public static partial void SourceReadFailed(ILogger logger, string operationId, string processId, Exception exception);

        [LoggerMessage(9302, LogLevel.Error,
            "Layer-sourced executor failed job {OperationId} during {ProcessId} computation")]
        public static partial void ComputationFailed(ILogger logger, string operationId, string processId, Exception exception);
    }
}
