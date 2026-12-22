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
            await request.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
            var stagedReference = await StageIfEnabledAsync(managed, ndjsonTempPath, staged, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, request.ResolvedPath, overwrite: false);
            committed = true;
            return stagedReference;
        }
        finally
        {
            CleanupTempFiles(tempPath, ndjsonTempPath, committed);
        }
    }

    private sealed record TempWriteTarget(
        GeoJsonFeatureCollectionWriteRequest Request,
        string TempPath,
        string? NdjsonTempPath);

    private readonly record struct StagedTempFile(long Count, long Bytes, bool CanStage);

    private static async Task<string?> StageIfEnabledAsync(
        ManagedFeatureStreamContext? managed,
        string? ndjsonTempPath,
        StagedTempFile staged,
        CancellationToken cancellationToken)
        => managed is not null && staged.CanStage && ndjsonTempPath is not null
            ? await managed.StageAsync(ndjsonTempPath, staged.Count, staged.Bytes, cancellationToken).ConfigureAwait(false)
            : null;

    private static void CleanupTempFiles(string tempPath, string? ndjsonTempPath, bool committed)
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

    private static async Task<StagedTempFile> WriteTempFilesAsync(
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
        var state = new StagedTempFile(0, 0, ndjsonStream is not null);
        await foreach (var feature in target.Request.Source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var writtenFeature = target.Request.WriteFeature(geoJsonWriter, jsonWriter, feature);
            state = await AppendStagedLineAsync(ndjsonStream, ndjsonWriter, writtenFeature, state, cancellationToken)
                .ConfigureAwait(false);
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

    private static async Task<StagedTempFile> AppendStagedLineAsync(
        FileStream? ndjsonStream,
        GeoJsonArtifactWriter? ndjsonWriter,
        IFeature feature,
        StagedTempFile state,
        CancellationToken cancellationToken)
    {
        if (!state.CanStage || ndjsonStream is null || ndjsonWriter is null)
        {
            return state;
        }

        var line = FeatureStreamArtifact.SerializeLine(ndjsonWriter, feature);
        var lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
        if (lineBytes - 1L > DurableFeatureStream.MaximumLineBytes
            || state.Bytes + lineBytes > DurableFeatureStream.MaximumBytes)
        {
            return state with { CanStage = false };
        }

        await FeatureStreamArtifact.WriteNdjsonLineAsync(ndjsonStream, line, cancellationToken).ConfigureAwait(false);
        return new StagedTempFile(state.Count + 1, state.Bytes + lineBytes, true);
    }
}
