// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Geometries;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed class FeatureStreamOutSrException(string message) : InvalidOperationException(message);

internal sealed record FeatureStreamReprojectRequest
{
    public required string Reference { get; init; }

    public required ExecutionJobRecord Job { get; init; }

    public required Stream Destination { get; init; }

    public required IGeoprocessingFeatureStreamReader? Reader { get; init; }

    public required IServiceProvider Services { get; init; }

    public required int OutSrid { get; init; }

    public int WorkingSrid { get; init; }
}

internal static class FeatureStreamReprojectionWriter
{
    private static readonly byte[] CollectionPrefix = "{\"type\":\"FeatureCollection\",\"features\":["u8.ToArray();

    internal static async Task WriteAsync(FeatureStreamReprojectRequest request, CancellationToken cancellationToken)
    {
        if (!DurableFeatureStream.TryParse(request.Reference, out _) || request.Reader is null)
        {
            throw new InvalidDataException("The job artifact is not an available verified shared feature stream.");
        }

        var context = new RowReprojectContext(GeometryReprojector.From(request.Services), request.OutSrid, request.WorkingSrid);
        var writer = GeoJsonArtifactCodec.CreateWriter();
        var summary = new FeatureArtifactSpatialReferenceAccumulator();
        var output = new BoundedStreamWriter(request.Destination);
        long count = 0;

        await output.WriteAsync(CollectionPrefix, cancellationToken).ConfigureAwait(false);
        await foreach (var row in request.Reader.ReadRowsAsync(
            request.Reference, request.Job, DurableFeatureStream.MaximumBytes, cancellationToken).ConfigureAwait(false))
        {
            var feature = await ReprojectRowAsync(row, context, cancellationToken).ConfigureAwait(false);
            summary.Add(feature.Geometry, feature.Geometry is not null || row.HasProducerSpatialReference);
            var payload = SerializeFeatureBytes(writer, feature);
            if (count > 0)
            {
                await output.WriteAsync(","u8.ToArray(), cancellationToken).ConfigureAwait(false);
            }

            await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            count++;
        }

        var crs = count == 0 && request.WorkingSrid > 0
            ? new FeatureArtifactSpatialReference("known", request.OutSrid)
            : summary.Value;
        await WriteTrailerAsync(output, crs, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<IFeature> ReprojectRowAsync(
        VerifiedFeatureRow row,
        RowReprojectContext context,
        CancellationToken cancellationToken)
    {
        var geometry = row.Feature.Geometry;
        if (geometry is null || geometry.IsEmpty)
        {
            return row.Feature;
        }

        var fromSrid = geometry.SRID > 0 ? geometry.SRID : context.WorkingSrid;
        if (fromSrid <= 0)
        {
            throw new FeatureStreamOutSrException(
                $"env:outSR={context.OutSrid.ToString(CultureInfo.InvariantCulture)} could not be applied: " +
                "the input spatial reference is unknown.");
        }

        var source = PrepareSourceGeometry(geometry, fromSrid);
        var reprojected = await context.Reprojector.ReprojectAsync(source, context.OutSrid, cancellationToken)
            .ConfigureAwait(false);
        if (reprojected is null)
        {
            throw new FeatureStreamOutSrException(
                $"env:outSR={context.OutSrid.ToString(CultureInfo.InvariantCulture)} is not supported from SRID " +
                $"{fromSrid.ToString(CultureInfo.InvariantCulture)}.");
        }

        var normalized = RingWindingNormalizer.NormalizeToRightHandRule(reprojected);
        normalized.SRID = context.OutSrid;
        return new Feature(normalized, row.Feature.Attributes);
    }

    private static Geometry PrepareSourceGeometry(Geometry geometry, int fromSrid)
    {
        if (geometry.SRID == fromSrid)
        {
            return geometry;
        }

        var copy = geometry.Copy();
        copy.SRID = fromSrid;
        return copy;
    }

    private static byte[] SerializeFeatureBytes(GeoJsonArtifactWriter writer, IFeature feature)
    {
        var json = writer.Write(feature);
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > DurableFeatureStream.MaximumLineBytes)
        {
            throw new InvalidDataException("The feature exceeds the bounded row limit.");
        }

        return bytes;
    }

    private static async Task WriteTrailerAsync(
        BoundedStreamWriter output,
        FeatureArtifactSpatialReference crs,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var jsonWriter = new Utf8JsonWriter(buffer))
        {
            jsonWriter.WriteStartObject();
            crs.Write(jsonWriter);
            jsonWriter.WriteEndObject();
        }

        var metadata = buffer.ToArray();
        await output.WriteAsync("],"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(metadata.AsMemory(1, metadata.Length - 2), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync("}"u8.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct RowReprojectContext(GeometryReprojector Reprojector, int OutSrid, int WorkingSrid);

    private sealed class BoundedStreamWriter(Stream destination)
    {
        private long _writtenBytes;

        internal async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            if (bytes.Length > 0 && _writtenBytes > DurableFeatureStream.MaximumBytes - bytes.Length)
            {
                throw new InvalidDataException("The feature stream exceeds the configured byte limit.");
            }

            await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            _writtenBytes += bytes.Length;
        }
    }
}
