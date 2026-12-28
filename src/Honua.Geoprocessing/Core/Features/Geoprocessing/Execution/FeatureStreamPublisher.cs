// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.ControlPlane.Abstractions;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed record FeatureStreamPublishRequest
{
    public required IAsyncEnumerable<IFeature> Features { get; init; }
    public required string ProcessId { get; init; }
    public long InputCount { get; init; } = -1;
    public required string OutputRootDirectory { get; init; }
    public required string OperationId { get; init; }
    public long InlineThresholdBytes { get; init; } = FeatureStreamArtifact.DefaultInlineThresholdBytes;
    public IJobExecutionContext? ExecutionContext { get; init; }
    public IReadOnlyList<(string Name, object Value)>? ExtraInlineMembers { get; init; }
    public GeoprocessingStreamingLimits? Limits { get; init; }
}

internal static class FeatureStreamPublisher
{
    internal readonly record struct PublishResult(string ArtifactReference, long OutputCount);

    public static async Task<PublishResult> PublishAsync(
        FeatureStreamPublishRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Features);
        ArgumentNullException.ThrowIfNull(request.ProcessId);
        ArgumentNullException.ThrowIfNull(request.OutputRootDirectory);
        ArgumentOutOfRangeException.ThrowIfNegative(request.InlineThresholdBytes);

        var managed = request.ExecutionContext as ManagedFeatureStreamContext;
        var limits = ResolveLimits(managed, request.Limits);
        var stagingUnavailable = IsStagingUnavailable(managed);
        var inlineThresholdBytes = ResolveInlineThreshold(request.InlineThresholdBytes, managed);

        var buffer = new List<(IFeature Feature, string Line)>();
        var writer = GeoJsonArtifactCodec.CreateWriter();
        var metadata = new FeatureStreamMetadataAccumulator();
        using var scratchReservation = managed?.ScratchBudget?.BeginReservation();
        await using var spill = new SpillFileScope();

        long bufferedBytes = 0;
        long totalBytes = 0;
        long count = 0;

        await foreach (var feature in request.Features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            metadata.Observe(feature);
            var line = FeatureStreamArtifact.SerializeLine(writer, feature);
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (lineBytes > limits.MaxStreamRowBytes)
            {
                throw new TransformInputException(
                    string.Create(CultureInfo.InvariantCulture,
                        $"A serialized feature exceeds the {limits.MaxStreamRowBytes} byte row limit."));
            }

            totalBytes += lineBytes + 1L;
            if (totalBytes > limits.MaxStreamBytes)
            {
                throw new TransformInputException(
                    string.Create(CultureInfo.InvariantCulture,
                        $"The feature stream exceeds the {limits.MaxStreamBytes} byte output limit."));
            }

            count++;
            if (!spill.IsOpen)
            {
                buffer.Add((feature, line));
                bufferedBytes += lineBytes + 1L;
                if (bufferedBytes < inlineThresholdBytes)
                {
                    continue;
                }

                if (stagingUnavailable)
                {
                    throw StagingRequired(inlineThresholdBytes);
                }

                scratchReservation?.Reserve(bufferedBytes);
                var spillPath = FeatureStreamArtifact.AllocateSpillPath(request.OutputRootDirectory, request.OperationId, request.ProcessId);
                spill.Open(spillPath);
                foreach (var buffered in buffer)
                {
                    await FeatureStreamArtifact.WriteNdjsonLineAsync(spill.Stream!, buffered.Line, cancellationToken).ConfigureAwait(false);
                }

                buffer.Clear();
                buffer.TrimExcess();
            }
            else
            {
                scratchReservation?.Reserve(lineBytes + 1L);
                await FeatureStreamArtifact.WriteNdjsonLineAsync(spill.Stream!, line, cancellationToken).ConfigureAwait(false);
            }
        }

        if (spill.IsOpen)
        {
            await spill.CloseStreamAsync(cancellationToken).ConfigureAwait(false);
            if (managed is not null)
            {
                var reference = await managed.StageAsync(
                    new FeatureStreamStageRequest
                    {
                        Path = spill.FilePath!,
                        Count = count,
                        Bytes = totalBytes,
                        Metadata = metadata.BuildSummary(),
                    },
                    cancellationToken).ConfigureAwait(false);
                return new PublishResult(reference, count);
            }

            // Compatibility for isolated codec/executor tests. Every production
            // managed dispatch installs ManagedFeatureStreamContext, even without a store.
            spill.RetainFile();
            return new PublishResult(FeatureStreamArtifact.BuildStreamReference(spill.FilePath!, count, totalBytes), count);
        }

        var extraMembers = BuildInlineExtraMembers(request.InputCount, request.ExtraInlineMembers);
        var payload = FeatureCollectionArtifact.WriteFeatureCollection(
            buffer.Select(item => item.Feature).ToArray(), request.ProcessId, extraMembers);
        return new PublishResult(FeatureCollectionArtifact.BuildDataUri(payload), count);
    }

    private sealed class SpillFileScope : IAsyncDisposable
    {
        private bool _retainFile;

        public FileStream? Stream { get; private set; }
        public string? FilePath { get; private set; }
        public bool IsOpen => FilePath is not null;

        public void Open(string path)
        {
            FilePath = path;
            // AllocateSpillPath makes the streams directory owner-only, so other local users cannot reach the spill.
            Stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        }

        public async Task CloseStreamAsync(CancellationToken cancellationToken)
        {
            if (Stream is null)
            {
                return;
            }

            await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await Stream.DisposeAsync().ConfigureAwait(false);
            Stream = null;
        }

        public void RetainFile() => _retainFile = true;

        public async ValueTask DisposeAsync()
        {
            if (Stream is not null)
            {
                await Stream.DisposeAsync().ConfigureAwait(false);
                Stream = null;
            }

            if (!_retainFile && FilePath is not null)
            {
                FileSinkInputReader.TryDeleteTempFile(FilePath);
            }
        }
    }

    private static GeoprocessingStreamingLimits ResolveLimits(
        ManagedFeatureStreamContext? managed,
        GeoprocessingStreamingLimits? explicitLimits)
    {
        var baseLimits = explicitLimits ?? managed?.StreamingLimits ?? GeoprocessingStreamingLimits.Default;
        return baseLimits with
        {
            MaxStreamBytes = Math.Min(baseLimits.MaxStreamBytes, DurableFeatureStream.MaximumBytes),
            MaxStreamRowBytes = Math.Min(baseLimits.MaxStreamRowBytes, DurableFeatureStream.MaximumLineBytes),
        };
    }

    private static bool IsStagingUnavailable(ManagedFeatureStreamContext? managed)
        => managed is { Store: null } or { Options.Enabled: false };

    private static long ResolveInlineThreshold(
        long requestedThreshold,
        ManagedFeatureStreamContext? managed)
    {
        var threshold = Math.Min(requestedThreshold, FeatureStreamArtifact.DefaultInlineThresholdBytes);
        if (managed is null)
        {
            return threshold;
        }

        // Without staging the output stays inline up to the operator's inline ceiling instead of failing at 1 MiB.
        return IsStagingUnavailable(managed)
            ? managed.Options.MaxInlineArtifactBytes
            : Math.Min(threshold, managed.Options.MaxInlineArtifactBytes);
    }

    private static List<(string Name, object Value)>? BuildInlineExtraMembers(
        long inputCount,
        IReadOnlyList<(string Name, object Value)>? extraInlineMembers)
    {
        if (inputCount < 0 && extraInlineMembers is null or { Count: 0 })
        {
            return null;
        }

        var members = new List<(string Name, object Value)>((extraInlineMembers?.Count ?? 0) + 1);
        if (inputCount >= 0)
        {
            members.Add(("inputCount", inputCount));
        }

        if (extraInlineMembers is not null)
        {
            members.AddRange(extraInlineMembers);
        }

        return members;
    }

    private static TransformInputException StagingRequired(long inlineCeilingBytes)
        => new(
            string.Create(CultureInfo.InvariantCulture,
                $"The output is larger than the {inlineCeilingBytes / (1024.0 * 1024.0):0.##} MiB that can be returned without output staging. ") +
            "Enable shared output staging (Geoprocessing__OutputStaging__Enabled=true with " +
            "Geoprocessing__OutputStaging__Provider=object-storage) to produce larger outputs.");
}
