// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class GeoJsonFileSinkExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "sink.geojson-file";

    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly ILogger<GeoJsonFileSinkExecutor> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;

    public GeoJsonFileSinkExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger<GeoJsonFileSinkExecutor> logger,
        IServiceScopeFactory? scopeFactory = null)
    {
        _options = options;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    // Test-friendly overload; production DI always resolves the logger.
    internal GeoJsonFileSinkExecutor(IOptionsMonitor<GeoprocessingExecutorOptions> options)
        : this(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<GeoJsonFileSinkExecutor>.Instance)
    {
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

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(10, "Parsing sink inputs", cancellationToken).ConfigureAwait(false);

        var sinkRead = new FileSinkInputReader(HandledProcessId, _options.CurrentValue).Read(job, context);
        if (sinkRead.Rejection is { } inputRejection)
        {
            return inputRejection;
        }

        var read = sinkRead.Inputs!;
        var (path, outputRoot, resolvedPath, source) = (read.RequestedPath, read.OutputRoot, read.ResolvedPath, read.Source);

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(50, "Writing GeoJSON file", cancellationToken).ConfigureAwait(false);

        SinkWriteOutcome outcome;
        try
        {
            outcome = await WriteWithScopeAsync((resolvedPath, source), context, cancellationToken).ConfigureAwait(false);
        }
        catch (TransformInputException ex)
        {
            return JobExecutionResult.Failed($"{HandledProcessId} failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.SinkWriteFailed(_logger, job.OperationId, HandledProcessId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} write failed: {ex.GetType().Name}.");
        }

        var (stagedReference, written, rejected) = outcome;

        // The rename committed an immutable output. Preserve its receipt even when
        // cancellation arrives after commit, independently of the cancelled job token.
        await context.RecordCommittedEffectAsync(
            SinkResultArtifact.Build(HandledProcessId,
                ("path", Path.GetRelativePath(outputRoot, resolvedPath)),
                ("requestedPath", path), ("attempt", job.AttemptCount), ("committed", true),
                ("staged", stagedReference is not null), ("featuresWritten", written), ("featuresRejected", rejected)),
            CancellationToken.None).ConfigureAwait(false);
        if (stagedReference is not null)
        {
            await context.RecordCommittedEffectAsync(stagedReference, CancellationToken.None).ConfigureAwait(false);
        }

        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", CancellationToken.None).ConfigureAwait(false);

        return JobExecutionResult.Succeeded() with { CompletedWithCommittedEffects = true };
    }

    private readonly record struct SinkWriteOutcome(string? StagedReference, long Written, long Rejected);

    private async Task<SinkWriteOutcome> WriteWithScopeAsync(
        (string ResolvedPath, IAsyncEnumerable<IFeature> Source) target,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var counts = new long[2];
        AsyncServiceScope? transformScope = _scopeFactory?.CreateAsyncScope();
        try
        {
            var reprojector = transformScope is { } scope
                ? GeometryReprojector.From(scope.ServiceProvider)
                : GeometryReprojector.InMemory;
            var stagedReference = await AtomicGeoJsonFeatureCollectionWriter.WriteAndCommitAsync(
                new GeoJsonFeatureCollectionWriteRequest
                {
                    ResolvedPath = target.ResolvedPath,
                    Source = ReprojectToWgs84Async(target.Source, reprojector, cancellationToken),
                    Context = context,
                    WriteFeature = (geoJsonWriter, jsonWriter, feature) =>
                        WriteCountedFeature((geoJsonWriter, jsonWriter), feature, counts),
                },
                cancellationToken).ConfigureAwait(false);
            return new SinkWriteOutcome(stagedReference, counts[0], counts[1]);
        }
        finally
        {
            if (transformScope is { } scope)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static Feature WriteCountedFeature(
        (NetTopologySuite.IO.GeoJsonWriter GeoJson, Newtonsoft.Json.JsonTextWriter Json) writers,
        IFeature feature,
        long[] counts)
    {
        Feature original;
        Feature geoJson;
        if (feature is GeoJsonFileFeature pair)
        {
            (original, geoJson) = (pair.Original, pair.Wgs84);
        }
        else
        {
            original = feature as Feature ?? new Feature(feature.Geometry, feature.Attributes);
            geoJson = original;
        }

        writers.GeoJson.Write(geoJson, writers.Json);
        counts[geoJson.Geometry is null ? 1 : 0]++;
        return original;
    }

    private sealed class GeoJsonFileFeature(Feature original, Feature wgs84) : IFeature
    {
        public Feature Original { get; } = original;

        public Feature Wgs84 { get; } = wgs84;

        public NetTopologySuite.Geometries.Geometry? Geometry
        {
            get => Original.Geometry;
            set => Original.Geometry = value;
        }

        public NetTopologySuite.Geometries.Envelope? BoundingBox
        {
            get => Original.BoundingBox;
            set => Original.BoundingBox = value;
        }

        public IAttributesTable Attributes
        {
            get => Original.Attributes;
            set => Original.Attributes = value;
        }
    }

    private static async IAsyncEnumerable<IFeature> ReprojectToWgs84Async(
        IAsyncEnumerable<IFeature> source,
        GeometryReprojector reprojector,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Geometry is not { } geometry || geometry.SRID is 0 or GeometryReprojector.GeodeticSrid)
            {
                yield return feature;
                continue;
            }

            if (geometry.SRID < 0)
            {
                throw new TransformInputException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"GeoJSON output requires WGS 84 (EPSG:4326) coordinates; geometry SRID {geometry.SRID} is invalid."));
            }

            var reprojected = await reprojector
                .ReprojectAsync(geometry, GeometryReprojector.GeodeticSrid, cancellationToken)
                .ConfigureAwait(false);
            if (reprojected is null)
            {
                throw new TransformInputException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"GeoJSON output requires WGS 84 (EPSG:4326) coordinates and SRID {geometry.SRID} could not be transformed to EPSG:4326."));
            }

            var original = feature as Feature ?? new Feature(feature.Geometry, feature.Attributes);
            yield return new GeoJsonFileFeature(original, new Feature(reprojected, feature.Attributes));
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9250, LogLevel.Error,
            "Sink executor failed job {OperationId} during {ProcessId} write")]
        public static partial void SinkWriteFailed(
            ILogger logger, string operationId, string processId, Exception exception);
    }
}

internal static class SinkResultArtifact
{
    public const string DataUriPrefix = "data:application/json;base64,";

    public static string Build(string processId, params (string Name, object Value)[] members)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("processId", processId);
            foreach (var (name, value) in members)
            {
                switch (value)
                {
                    case long l:
                        writer.WriteNumber(name, l);
                        break;
                    case int i:
                        writer.WriteNumber(name, i);
                        break;
                    case bool b:
                        writer.WriteBoolean(name, b);
                        break;
                    default:
                        writer.WriteString(name, value?.ToString() ?? string.Empty);
                        break;
                }
            }

            writer.WriteEndObject();
        }

        return DataUriPrefix + Convert.ToBase64String(buffer.ToArray());
    }
}
