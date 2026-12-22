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
            var target = new TempWriteTarget(request, tempPath, ndjsonTempPath);
            var staged = await WriteTempFilesAsync(target, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var stagedReference = await StageIfEnabledAsync(managed, staged, cancellationToken)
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

    private sealed record TempWriteTarget(
        GeoJsonFeatureCollectionWriteRequest Request,
        string TempPath,
        string? NdjsonTempPath);

    private sealed class StagedTempState(string? path, FileStream? stream, GeoJsonArtifactWriter? writer)
    {
        public string? Path { get; } = path;
        public FileStream? Stream { get; } = stream;
        public GeoJsonArtifactWriter? Writer { get; set; } = writer;
        public long Count { get; set; }
        public long Bytes { get; set; }
    }

    private static async Task<string?> StageIfEnabledAsync(
        ManagedFeatureStreamContext? managed,
        StagedTempState staged,
        CancellationToken cancellationToken)
        => managed is not null && staged.Writer is not null && staged.Path is not null
            ? await managed.StageAsync(staged.Path, staged.Count, staged.Bytes, cancellationToken).ConfigureAwait(false)
            : null;

    private static async Task<StagedTempState> WriteTempFilesAsync(
        TempWriteTarget target,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target.Request.ResolvedPath)!);
        var geoJsonWriter = new GeoJsonWriter();
        var ndjsonWriter = target.NdjsonTempPath is null ? null : GeoJsonArtifactCodec.CreateWriter();
        await using var stream = new FileStream(
            target.TempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);
        await using var textWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        using var jsonWriter = new JsonTextWriter(textWriter);
        await using var ndjsonStream = target.NdjsonTempPath is null
            ? null
            : new FileStream(target.NdjsonTempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);

        await WriteCollectionHeaderAsync(jsonWriter, cancellationToken).ConfigureAwait(false);
        var state = new StagedTempState(target.NdjsonTempPath, ndjsonStream, ndjsonWriter);
        await foreach (var feature in target.Request.Source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var writtenFeature = target.Request.WriteFeature(geoJsonWriter, jsonWriter, feature);
            await AppendStagedLineAsync(state, writtenFeature, cancellationToken).ConfigureAwait(false);
        }

        await WriteCollectionFooterAsync(jsonWriter, ndjsonStream, cancellationToken).ConfigureAwait(false);
        return state;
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

        var line = FeatureStreamArtifact.SerializeLine(state.Writer, feature);
        var lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
        if (lineBytes - 1L > DurableFeatureStream.MaximumLineBytes
            || state.Bytes + lineBytes > DurableFeatureStream.MaximumBytes)
        {
            state.Writer = null;
            return;
        }

        await FeatureStreamArtifact.WriteNdjsonLineAsync(state.Stream, line, cancellationToken).ConfigureAwait(false);
        state.Count++;
        state.Bytes += lineBytes;
    }
}
