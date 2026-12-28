// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using Newtonsoft.Json;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class QuarantineSinkExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "sink.quarantine";

    private const string DefaultReasonField = "_quarantine_reason";

    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly ILogger<QuarantineSinkExecutor> _logger;

    public QuarantineSinkExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger<QuarantineSinkExecutor> logger)
    {
        _options = options;
        _logger = logger;
    }

    // Test-friendly overload; production DI always resolves the logger.
    internal QuarantineSinkExecutor(IOptionsMonitor<GeoprocessingExecutorOptions> options)
        : this(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<QuarantineSinkExecutor>.Instance)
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
        await context.ReportProgressAsync(10, "Parsing quarantine inputs", cancellationToken).ConfigureAwait(false);

        var sinkRead = new FileSinkInputReader(HandledProcessId, _options.CurrentValue).Read(job, context);
        if (sinkRead.Rejection is { } inputRejection)
        {
            return inputRejection;
        }

        var read = sinkRead.Inputs!;
        var (resolvedPath, source) = (read.ResolvedPath, read.Source);
        var inputs = read.Inputs;

        var reasonField = inputs.GetOrDefault("reasonField", DefaultReasonField);
        var batchId = inputs.GetOrDefault("batchId", job.OperationId);

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(50, "Writing quarantine artifact", cancellationToken).ConfigureAwait(false);

        long quarantined = 0;
        var tagOptions = new QuarantineTagOptions(batchId, reasonField);
        string? stagedReference;
        try
        {
            stagedReference = await AtomicGeoJsonFeatureCollectionWriter.WriteAndCommitAsync(
                new GeoJsonFeatureCollectionWriteRequest
                {
                    ResolvedPath = resolvedPath,
                    Source = source,
                    Context = context,
                    WriteFeature = (geoJsonWriter, jsonWriter, feature) =>
                    {
                        quarantined++;
                        return WriteTaggedOrPlaceholder(geoJsonWriter, jsonWriter, new TaggedWriteInput(feature, tagOptions));
                    },
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.SinkWriteFailed(_logger, job.OperationId, HandledProcessId, ex);
            return JobExecutionResult.Failed($"{HandledProcessId} write failed: {ex.GetType().Name}.");
        }

        // The rename committed an immutable output. Preserve its receipt even when
        // cancellation arrives after commit, independently of the cancelled job token.
        await RecordQuarantineEffectsAsync(context, job, new QuarantineOutcome(read, stagedReference, quarantined))
            .ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", CancellationToken.None).ConfigureAwait(false);

        return JobExecutionResult.Succeeded() with { CompletedWithCommittedEffects = true };
    }

    private sealed record QuarantineTagOptions(string BatchId, string ReasonField);

    private sealed record TaggedWriteInput(IFeature Feature, QuarantineTagOptions Options);

    private sealed record QuarantineOutcome(FileSinkInputs Read, string? StagedReference, long Quarantined);

    private static Feature WriteTaggedOrPlaceholder(
        NetTopologySuite.IO.GeoJsonWriter geoJsonWriter,
        JsonTextWriter jsonWriter,
        TaggedWriteInput input)
    {
        var tagged = Tag(input.Feature, input.Options.BatchId, input.Options.ReasonField);
        try
        {
            var rawJson = SerializeFeatureToString(geoJsonWriter, tagged);
            jsonWriter.WriteRawValue(rawJson);
            return tagged;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Serialize to an isolated buffer first so a mid-feature failure never corrupts the outer JSON array.
            var placeholder = Placeholder(input.Options.BatchId, input.Options.ReasonField, "Feature could not be serialized.");
            geoJsonWriter.Write(placeholder, jsonWriter);
            return placeholder;
        }
    }

    private static string SerializeFeatureToString(
        NetTopologySuite.IO.GeoJsonWriter geoJsonWriter,
        Feature feature)
    {
        using var buffer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var featureWriter = new JsonTextWriter(buffer);
        geoJsonWriter.Write(feature, featureWriter);
        featureWriter.Flush();
        return buffer.ToString();
    }

    private static async Task RecordQuarantineEffectsAsync(
        IJobExecutionContext context,
        ExecutionJobRecord job,
        QuarantineOutcome outcome)
    {
        await context.RecordCommittedEffectAsync(
            SinkResultArtifact.Build(HandledProcessId,
                ("path", Path.GetRelativePath(outcome.Read.OutputRoot, outcome.Read.ResolvedPath)),
                ("requestedPath", outcome.Read.RequestedPath), ("attempt", job.AttemptCount), ("committed", true),
                ("staged", outcome.StagedReference is not null), ("featuresQuarantined", outcome.Quarantined)),
            CancellationToken.None).ConfigureAwait(false);
        if (outcome.StagedReference is not null)
        {
            await context.RecordCommittedEffectAsync(outcome.StagedReference, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static Feature Tag(IFeature feature, string batchId, string reasonField)
    {
        var attributes = new AttributesTable();
        if (feature.Attributes is not null)
        {
            foreach (var name in feature.Attributes.GetNames())
            {
                attributes.Add(name, feature.Attributes.GetOptionalValue(name));
            }
        }

        if (!attributes.Exists("_batch_id"))
        {
            attributes.Add("_batch_id", batchId);
        }

        if (!attributes.Exists(reasonField))
        {
            attributes.Add(reasonField, "unspecified");
        }

        return new Feature(feature.Geometry, attributes);
    }

    private static Feature Placeholder(string batchId, string reasonField, string detail)
    {
        var attributes = new AttributesTable { { "_batch_id", batchId } };
        var value = $"serialization-failed: {detail}";
        if (attributes.Exists(reasonField))
        {
            attributes[reasonField] = value;
        }
        else
        {
            attributes.Add(reasonField, value);
        }
        return new Feature(null, attributes);
    }

    private static partial class Log
    {
        [LoggerMessage(9255, LogLevel.Error,
            "Sink executor failed job {OperationId} during {ProcessId} write")]
        public static partial void SinkWriteFailed(
            ILogger logger, string operationId, string processId, Exception exception);
    }
}
