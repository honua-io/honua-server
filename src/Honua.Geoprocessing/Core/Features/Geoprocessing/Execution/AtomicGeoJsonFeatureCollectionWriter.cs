// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.ControlPlane.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using Newtonsoft.Json;

namespace Honua.Geoprocessing.Execution;

internal sealed record GeoJsonFeatureCollectionWriteRequest
{
    public required string ResolvedPath { get; init; }

    public required IAsyncEnumerable<IFeature> Source { get; init; }

    public required IJobExecutionContext Context { get; init; }

    public required Func<GeoJsonWriter, JsonTextWriter, IFeature, IFeature> WriteFeature { get; init; }
}

internal static class AtomicGeoJsonFeatureCollectionWriter
{
    public static async Task<string?> WriteAndCommitAsync(
        GeoJsonFeatureCollectionWriteRequest request,
        CancellationToken cancellationToken)
    {
        // Write to a sibling temp file first and atomically move it onto the destination
        // only after a fully successful write so failures never leave partial outputs.
        var tempPath = request.ResolvedPath + ".tmp-" + Guid.NewGuid().ToString("N");
        var managed = request.Context as ManagedFeatureStreamContext;
        var stageEnabled = managed is { Store: not null, Jobs: not null, Options.Enabled: true };
        var ndjsonTempPath = stageEnabled ? request.ResolvedPath + ".ndjson.tmp-" + Guid.NewGuid().ToString("N") : null;
        var committed = false;
        try
        {
            var paths = new TempFilePair(tempPath, ndjsonTempPath);
            var stagedReference = await WriteAndStageAsync(request, paths, cancellationToken)
                .ConfigureAwait(false);
            // Another attempt can take over the job during the upload, so ownership is checked after it.
            await request.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, request.ResolvedPath, overwrite: false);
            committed = true;
            return stagedReference;
        }
        finally
        {
            if (!committed)
            {
                FileSinkInputReader.TryDeleteTempFile(tempPath);
            }

            if (ndjsonTempPath is not null)
            {
                FileSinkInputReader.TryDeleteTempFile(ndjsonTempPath);
            }
        }
    }

    private readonly record struct TempFilePair(string GeoJsonTempPath, string? NdjsonTempPath);

    private static async Task<string?> WriteAndStageAsync(
        GeoJsonFeatureCollectionWriteRequest request,
        TempFilePair paths,
        CancellationToken cancellationToken)
    {
        var managed = request.Context as ManagedFeatureStreamContext;
        using var scratchReservation = managed?.ScratchBudget?.BeginReservation();
        var target = new TempWriteTarget
        {
            Request = request,
            TempPath = paths.GeoJsonTempPath,
            NdjsonTempPath = paths.NdjsonTempPath,
            Limits = managed?.StreamingLimits,
            ScratchReservation = scratchReservation,
        };
        var staged = await WriteTempFilesAsync(target, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await StageIfEnabledAsync(managed, staged, cancellationToken).ConfigureAwait(false);
    }

    private sealed record TempWriteTarget
    {
        public required GeoJsonFeatureCollectionWriteRequest Request { get; init; }
        public required string TempPath { get; init; }
        public string? NdjsonTempPath { get; init; }
        public GeoprocessingStreamingLimits? Limits { get; init; }
        public ScratchDiskReservation? ScratchReservation { get; init; }
    }

    private sealed class StagedTempState
    {
        public string? Path { get; init; }
        public FileStream? Stream { get; init; }
        public GeoJsonArtifactWriter? Writer { get; set; }
        public required GeoprocessingStreamingLimits Limits { get; init; }
        public ScratchDiskReservation? ScratchReservation { get; init; }
        public FeatureStreamMetadataAccumulator Metadata { get; } = new();
        public long Count { get; set; }
        public long Bytes { get; set; }
    }

    private sealed record WriteRunContext
    {
        public required TempWriteTarget Target { get; init; }
        public required StagedTempState State { get; init; }
        public required FileStream GeoJsonStream { get; init; }
        public required JsonTextWriter JsonWriter { get; init; }
        public required GeoJsonWriter GeoJsonWriter { get; init; }
    }

    private static async Task<string?> StageIfEnabledAsync(
        ManagedFeatureStreamContext? managed,
        StagedTempState staged,
        CancellationToken cancellationToken)
        => managed is not null && staged.Writer is not null && staged.Path is not null
            ? await managed.StageAsync(
                new FeatureStreamStageRequest
                {
                    Path = staged.Path,
                    Count = staged.Count,
                    Bytes = staged.Bytes,
                    Metadata = staged.Metadata.BuildSummary(),
                },
                cancellationToken)
                .ConfigureAwait(false)
            : null;

    private static async Task<StagedTempState> WriteTempFilesAsync(
        TempWriteTarget target,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target.Request.ResolvedPath)!);
        await using var stream = new FileStream(
            target.TempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);
        await using var textWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        using var jsonWriter = new JsonTextWriter(textWriter);
        await using var ndjsonStream = target.NdjsonTempPath is null
            ? null
            : new FileStream(target.NdjsonTempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);

        await WriteCollectionHeaderAsync(jsonWriter, cancellationToken).ConfigureAwait(false);
        var state = new StagedTempState
        {
            Path = target.NdjsonTempPath,
            Stream = ndjsonStream,
            Writer = target.NdjsonTempPath is null ? null : GeoJsonArtifactCodec.CreateWriter(),
            Limits = target.Limits ?? GeoprocessingStreamingLimits.Default,
            ScratchReservation = target.ScratchReservation,
        };
        var run = new WriteRunContext
        {
            Target = target,
            State = state,
            GeoJsonStream = stream,
            JsonWriter = jsonWriter,
            GeoJsonWriter = new GeoJsonWriter(),
        };
        await WriteFeaturesLoopAsync(run, cancellationToken).ConfigureAwait(false);
        await WriteCollectionFooterAsync(jsonWriter, ndjsonStream, cancellationToken).ConfigureAwait(false);
        return state;
    }

    private static async Task WriteFeaturesLoopAsync(WriteRunContext run, CancellationToken cancellationToken)
    {
        long trackedGeoJsonBytes = 0;
        await foreach (var feature in run.Target.Request.Source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var writtenFeature = run.Target.Request.WriteFeature(run.GeoJsonWriter, run.JsonWriter, feature);
            await run.JsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
            var delta = run.GeoJsonStream.Length - trackedGeoJsonBytes;
            if (delta > 0)
            {
                run.State.ScratchReservation?.Reserve(delta);
                trackedGeoJsonBytes += delta;
            }

            await AppendStagedLineAsync(run.State, writtenFeature, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteCollectionHeaderAsync(JsonTextWriter jsonWriter, CancellationToken cancellationToken)
    {
        await jsonWriter.WriteStartObjectAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.WritePropertyNameAsync("type", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteValueAsync("FeatureCollection", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WritePropertyNameAsync("features", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteStartArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteCollectionFooterAsync(
        JsonTextWriter jsonWriter,
        FileStream? ndjsonStream,
        CancellationToken cancellationToken)
    {
        await jsonWriter.WriteEndArrayAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteEndObjectAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (ndjsonStream is not null)
        {
            await ndjsonStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AppendStagedLineAsync(
        StagedTempState state,
        IFeature feature,
        CancellationToken cancellationToken)
    {
        if (state.Stream is null || state.Writer is null)
        {
            return;
        }

        state.Metadata.Observe(feature);
        var line = FeatureStreamArtifact.SerializeLine(state.Writer, feature);
        var lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
        if (lineBytes - 1L > state.Limits.MaxStreamRowBytes
            || state.Bytes + lineBytes > state.Limits.MaxStreamBytes)
        {
            state.Writer = null;
            return;
        }

        state.ScratchReservation?.Reserve(lineBytes);
        await FeatureStreamArtifact.WriteNdjsonLineAsync(state.Stream, line, cancellationToken).ConfigureAwait(false);
        state.Count++;
        state.Bytes += lineBytes;
    }
}
