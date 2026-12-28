// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal abstract partial class FeatureCollectionTransformExecutor : IProcessExecutor
{
    private protected readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly ILogger _logger;
    private IReadOnlySet<string>? _processIds;

    protected FeatureCollectionTransformExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger logger)
    {
        _options = options;
        _logger = logger;
    }

    // Compatibility overload for subclasses that do not inject an ILogger. The
    // NullLogger silences the log output; subclasses should prefer the two-arg
    // constructor when they receive ILogger from DI.
    protected FeatureCollectionTransformExecutor(IOptionsMonitor<GeoprocessingExecutorOptions> options)
        : this(options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
    }

    protected abstract string ProcessId { get; }

    public IReadOnlySet<string> ProcessIds =>
        _processIds ??= new HashSet<string>(StringComparer.Ordinal) { ProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var parameters = job.Spec.Parameters;
        var resolved = GeoprocessingDispatchHelper.ResolveProcessId(parameters);
        if (!string.Equals(resolved, ProcessId, StringComparison.Ordinal))
        {
            return JobExecutionResult.Failed(
                $"Process id '{resolved ?? "<none>"}' is not handled by the {ProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, $"Parsing {ProcessId} inputs", cancellationToken).ConfigureAwait(false);

        var inputs = new StepInputReader(parameters);
        if (!inputs.TryGetRequired("input", out var inputUri, out var inputError))
        {
            return JobExecutionResult.InvalidInput($"Invalid {ProcessId} inputs: {inputError}");
        }

        // Open the input as a lazy feature stream. Spilled NDJSON streams are unbounded;
        // inline base64 data URIs remain bounded by MaxArtifactBytes for back-compat.
        // Pass OutputRootDirectory so path-traversal injections in the reference are rejected.
        if (!FeatureStreamArtifact.TryOpenRead(
                inputUri, out var parseError, out var inputStream, _options.CurrentValue.MaxArtifactBytes,
                _options.CurrentValue.OutputRootDirectory, context))
        {
            return JobExecutionResult.InvalidInput($"Invalid {ProcessId} inputs: 'input' {parseError}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(40, $"Applying {ProcessId}", cancellationToken).ConfigureAwait(false);

        var execution = new TransformExecutionInput
        {
            Job = job,
            Context = context,
            InputUri = inputUri,
            InputStream = inputStream,
            Inputs = inputs,
        };
        var (published, failure) = await InvokeRunAsync(execution, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.PublishArtifactAsync(published.ArtifactReference, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{ProcessId} completed", cancellationToken).ConfigureAwait(false);

        return JobExecutionResult.Succeeded();
    }

    private async Task<(FeatureStreamPublisher.PublishResult Published, JobExecutionResult? Failure)> InvokeRunAsync(
        TransformExecutionInput execution,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await RunAsync(execution, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ScratchDiskQuotaExceededException ex)
        {
            return (default, JobExecutionResult.Failed(ex.PublicMessage) with { IsRetryable = ex.IsWorkerContention });
        }
        catch (TransformInputException ex)
        {
            return (default, JobExecutionResult.InvalidInput($"Invalid {ProcessId} inputs: {ex.PublicMessage}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.TransformComputationFailed(_logger, execution.Job.OperationId, ProcessId, ex);
            return (default, JobExecutionResult.Failed($"{ProcessId} computation failed: {ex.GetType().Name}."));
        }
    }

    private sealed record TransformExecutionInput
    {
        public required ExecutionJobRecord Job { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required string InputUri { get; init; }
        public required IAsyncEnumerable<IFeature> InputStream { get; init; }
        public required StepInputReader Inputs { get; init; }
    }

    private Task<FeatureStreamPublisher.PublishResult> RunAsync(
        TransformExecutionInput execution,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var streamed = ApplyStream(execution.InputStream, execution.Inputs, cancellationToken);
        return streamed is not null
            ? PublishTransformOutputAsync(execution, new TransformOutputBatch(streamed, -1), cancellationToken)
            : RunBufferedAsync(execution, opts, cancellationToken);
    }

    private async Task<FeatureStreamPublisher.PublishResult> RunBufferedAsync(
        TransformExecutionInput execution,
        GeoprocessingExecutorOptions opts,
        CancellationToken cancellationToken)
    {
        // Buffered path: bounded-materialization transforms drain incrementally against explicit feature/byte caps.
        var source = await BoundedMaterializationGuard.DrainAsync(
            execution.InputStream,
            new BoundedMaterializationRequest
            {
                ProcessId = ProcessId,
                InputLabel = "input",
                InputReference = execution.InputUri,
                Options = opts,
            },
            cancellationToken).ConfigureAwait(false);

        await execution.Context.ReportProgressAsync(60, $"Encoding {ProcessId} artifact", cancellationToken).ConfigureAwait(false);
        var output = await ApplyAsync(source, execution.Inputs, execution.Context, cancellationToken).ConfigureAwait(false);
        return await PublishTransformOutputAsync(
            execution,
            new TransformOutputBatch(FeatureStreamArtifact.ToAsync(output, cancellationToken), source.Count),
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct TransformOutputBatch(IAsyncEnumerable<IFeature> Features, long InputCount);

    private Task<FeatureStreamPublisher.PublishResult> PublishTransformOutputAsync(
        TransformExecutionInput execution,
        TransformOutputBatch batch,
        CancellationToken cancellationToken)
    {
        var opts = _options.CurrentValue;
        var limits = (execution.Context as ManagedFeatureStreamContext)?.StreamingLimits ?? GeoprocessingStreamingLimits.From(opts);
        return FeatureStreamPublisher.PublishAsync(
            new FeatureStreamPublishRequest
            {
                Features = batch.Features,
                ProcessId = ProcessId,
                InputCount = batch.InputCount,
                OutputRootDirectory = opts.OutputRootDirectory,
                OperationId = execution.Job.OperationId,
                ExecutionContext = execution.Context,
                Limits = limits,
            },
            cancellationToken);
    }

    protected virtual IAsyncEnumerable<IFeature>? ApplyStream(
        IAsyncEnumerable<IFeature> source,
        StepInputReader inputs,
        CancellationToken cancellationToken) => null;

    protected virtual Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
        => Task.FromResult(Apply(source, inputs, cancellationToken));

    protected virtual List<IFeature> Apply(
        FeatureCollection source,
        StepInputReader inputs,
        CancellationToken cancellationToken)
        => throw new NotSupportedException(
            $"{ProcessId} implements neither {nameof(ApplyStream)} nor {nameof(Apply)}.");

    private static partial class Log
    {
        [LoggerMessage(9230, LogLevel.Error,
            "Transform executor failed job {OperationId} during {ProcessId} computation")]
        public static partial void TransformComputationFailed(
            ILogger logger, string operationId, string processId, Exception exception);
    }
}

// The original exception is kept for logs and is never included in the message returned to the caller.
internal sealed class TransformInputException(string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string PublicMessage { get; } = message;
}

internal readonly struct StepInputReader(IReadOnlyDictionary<string, string> parameters)
{
    private readonly string _prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";

    public bool TryGet(string name, out string? value)
    {
        if (parameters.TryGetValue(_prefix + name, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw;
            return true;
        }

        value = null;
        return false;
    }

    public bool TryGetRequired(string name, out string value, out string error)
    {
        if (TryGet(name, out var raw))
        {
            value = raw!;
            error = "";
            return true;
        }

        value = "";
        error = $"missing required input '{name}'";
        return false;
    }

    public string Require(string name)
    {
        if (TryGet(name, out var value))
        {
            return value!;
        }

        throw new TransformInputException($"missing required input '{name}'");
    }

    public string GetOrDefault(string name, string defaultValue)
        => TryGet(name, out var value) ? value! : defaultValue;

    public string? GetRawOrNull(string name)
        => parameters.TryGetValue(_prefix + name, out var raw) ? raw : null;

    public string GetRawOrDefault(string name, string defaultValue)
        => GetRawOrNull(name) ?? defaultValue;

    public int? OptionalSrid(string key) => TryGet(key, out _) ? RequireSrid(key) : null;

    public int RequireSrid(string key)
    {
        if (!TryGet(key, out var raw)
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            throw new TransformInputException($"requires a positive integer '{key}' option.");
        }

        return value;
    }

    public bool ReadBoolDefaultTrue(string name)
        => ParseOptionalBool(name) ?? true;

    public bool ReadBoolDefaultFalse(string name)
        => ParseOptionalBool(name) ?? false;

    private bool? ParseOptionalBool(string name)
    {
        if (!TryGet(name, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new TransformInputException($"'{name}' must be a boolean (true|false)"),
        };
    }

    public double ReadDistance()
    {
        if (!TryGet("distance", out var raw) || string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value)
            || value < 0)
        {
            throw new TransformInputException("'distance' must be a finite non-negative number");
        }

        return value;
    }

    public double ReadUnitFactor()
    {
        var raw = GetOrDefault("unit", "meters").Trim().ToLowerInvariant();
        return raw switch
        {
            "" or "meters" or "meter" or "m" => 1.0,
            "kilometers" or "kilometer" or "km" => 1000.0,
            "feet" or "foot" or "ft" => 0.3048,
            "miles" or "mile" or "mi" => 1609.344,
            _ => throw new TransformInputException(
                $"unit '{raw}' is not supported (allowed: meters, kilometers, feet, miles)"),
        };
    }
}
