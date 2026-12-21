// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Geoprocessing.Execution;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Cli;

internal static class GpRunArtifactWriter
{
    private const string DataUriScheme = "data:";
    private const int FlushThresholdBytes = 64 * 1024;

    internal readonly record struct WriteOutcome(long BytesWritten, string? Error);

    public static async Task<WriteOutcome> WriteAsync(string artifact, string outPath, string executorOutputRoot)
    {
        if (FeatureStreamArtifact.IsStreamReference(artifact))
        {
            if (!FeatureStreamArtifact.TryOpenRead(artifact, out var error, out var features, outputRootDirectory: executorOutputRoot))
            {
                return new WriteOutcome(0, $"the run produced a feature stream that cannot be written to --out: {error}.");
            }

            return new WriteOutcome(await WriteFeatureCollectionAsync(features, outPath).ConfigureAwait(false), null);
        }

        var bytes = DecodeInlineArtifact(artifact);
        await File.WriteAllBytesAsync(outPath, bytes).ConfigureAwait(false);
        return new WriteOutcome(bytes.LongLength, null);
    }

    internal static byte[] DecodeInlineArtifact(string artifact)
    {
        var comma = artifact.IndexOf(',', StringComparison.Ordinal);
        if (artifact.StartsWith(DataUriScheme, StringComparison.Ordinal) && comma > 0)
        {
            try
            {
                return Convert.FromBase64String(artifact[(comma + 1)..]);
            }
            catch (FormatException)
            {
                return Encoding.UTF8.GetBytes(artifact);
            }
        }

        return Encoding.UTF8.GetBytes(artifact);
    }

    private static async Task<long> WriteFeatureCollectionAsync(IAsyncEnumerable<IFeature> features, string outPath)
    {
        var featureWriter = GeoJsonArtifactCodec.CreateWriter();
        await using var file = File.Create(outPath);
        await using (var json = new Utf8JsonWriter(file))
        {
            json.WriteStartObject();
            json.WriteString("type", "FeatureCollection");
            json.WritePropertyName("features");
            json.WriteStartArray();
            await foreach (var feature in features.ConfigureAwait(false))
            {
                featureWriter.Write(json, feature);
                if (json.BytesPending > FlushThresholdBytes)
                {
                    await json.FlushAsync().ConfigureAwait(false);
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return file.Length;
    }
}
