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
            var (stagedCount, stagedBytes, canStage) = await WriteTempFilesAsync(
                request, tempPath, ndjsonTempPath, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            await request.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

            string? stagedReference = null;
            if (stageEnabled && canStage && ndjsonTempPath is not null)
            {
                stagedReference = await managed!.StageAsync(
                    ndjsonTempPath, stagedCount, stagedBytes, cancellationToken).ConfigureAwait(false);
            }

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

    private static async Task<(long Count, long Bytes, bool CanStage)> WriteTempFilesAsync(
        GeoJsonFeatureCollectionWriteRequest request,
        string tempPath,
        string? ndjsonTempPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(request.ResolvedPath)!);
        var geoJsonWriter = new GeoJsonWriter();
        var ndjsonWriter = ndjsonTempPath is null ? null : GeoJsonArtifactCodec.CreateWriter();
        await using var stream = new FileStream(
            tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);
        await using var textWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        using var jsonWriter = new JsonTextWriter(textWriter);
        await using var ndjsonStream = ndjsonTempPath is null
            ? null
            : new FileStream(ndjsonTempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536, useAsync: true);

        await jsonWriter.WriteStartObjectAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.WritePropertyNameAsync("type", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteValueAsync("FeatureCollection", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WritePropertyNameAsync("features", cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteStartArrayAsync(cancellationToken).ConfigureAwait(false);

        long count = 0;
        long bytes = 0;
        var canStage = ndjsonStream is not null;

        await foreach (var feature in request.Source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var writtenFeature = request.WriteFeature(geoJsonWriter, jsonWriter, feature);
            if (canStage && ndjsonStream is not null && ndjsonWriter is not null)
            {
                var line = FeatureStreamArtifact.SerializeLine(ndjsonWriter, writtenFeature);
                var lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
                if (lineBytes - 1L > DurableFeatureStream.MaximumLineBytes
                    || bytes + lineBytes > DurableFeatureStream.MaximumBytes)
                {
                    canStage = false;
                }
                else
                {
                    await FeatureStreamArtifact.WriteNdjsonLineAsync(ndjsonStream, line, cancellationToken).ConfigureAwait(false);
                    count++;
                    bytes += lineBytes;
                }
            }
        }

        await jsonWriter.WriteEndArrayAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.WriteEndObjectAsync(cancellationToken).ConfigureAwait(false);
        await jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (ndjsonStream is not null)
        {
            await ndjsonStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return (count, bytes, canStage);
    }
}
