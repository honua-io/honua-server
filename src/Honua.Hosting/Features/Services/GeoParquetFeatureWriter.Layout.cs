// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Apache.Arrow;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    public const string RowOrderMetadataKey = "honua.geoparquet.row_order";
    public const string RowsPerRowGroupMetadataKey = "honua.geoparquet.rows_per_row_group";
    public const string HilbertBboxCenterOrder = "hilbert-bbox-center";
    public const string SourceOrder = "source";

    private const int HilbertZoom = 16;

    private sealed class ArrowEncode
    {
        public required Schema Schema { get; init; }
        public required Func<ArrowParquetFileWriter, Task>? WriteBatches { get; init; }
        public required BoundedParquetStream Stream { get; init; }
        public GeoParquetLimits? Limits { get; init; }
        public NativeGeometryStatistics? Statistics { get; init; }
    }

    // A response batch is its own row group; artifact batches share groups sized by RowsPerRowGroup.
    private sealed class ParquetBatchWriter(ArrowParquetFileWriter writer, GeoParquetLimits limits, NativeGeometryStatistics? statistics)
    {
        public Task WriteAsync(RecordBatch batch, CancellationToken cancellationToken)
        {
            _ = statistics;
            return limits.RowsPerRowGroup is null
                ? writer.WriteRecordBatchAsync(batch, limits.MaxRowsPerBatch, cancellationToken)
                : writer.WriteBufferedRecordBatchAsync(batch, cancellationToken);
        }
    }

    private sealed class ArtifactNotes
    {
        public required IReadOnlyDictionary<string, string>? FileMetadata { get; init; }
        public required GeoParquetLimits Limits { get; init; }
        public required string RowOrder { get; init; }
    }

    private sealed class HilbertPass
    {
        public required int Srid { get; init; }
        public required GeometryLimits GeometryLimits { get; init; }
        public required bool ReturnZ { get; init; }
        public required bool ReturnM { get; init; }
        public required ILogger? Logger { get; init; }
    }

    private readonly record struct Axis(double Min, double Max, int Cells);

    private static async Task<BoundedParquetStream> WriteEncodedAsync(ArrowEncode encode, CancellationToken cancellationToken)
    {
        var stream = encode.Stream;
        try
        {
            await EncodeArrowParquetAsync(encode, cancellationToken).ConfigureAwait(false);
            WriteNativeGeometryColumn(stream, encode.Schema, encode.Statistics);
            stream.Position = 0;
            return stream;
        }
        catch (Exception) when (stream.LimitExceeded)
        {
            // Keep the shared budget contract even when the refusal occurs while writing the footer.
            stream.Dispose();
            throw encode.Limits is { } limits
                ? new GeoParquetLimitExceededException(OutputLimitBreach(limits))
                : new GeoParquetLimitExceededException();
        }
        catch (Exception ex) when (stream.StorageFull || IsStorageFull(ex))
        {
            stream.Dispose();
            throw new ServiceUnavailableException(ScratchFullClientMessage, ScratchFullRetryAfterSeconds);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static async Task EncodeArrowParquetAsync(ArrowEncode encode, CancellationToken cancellationToken)
    {
        await using var writer = await ArrowParquetFileWriter.CreateAsync(
                encode.Stream,
                WriteOptions(encode.Schema, encode.Limits, encode.Statistics),
                cancellationToken)
            .ConfigureAwait(false);
        if (encode.WriteBatches is { } writeBatches)
        {
            await writeBatches(writer).ConfigureAwait(false);
        }

        await writer.CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ArrowParquetWriteOptions WriteOptions(
        Schema schema,
        GeoParquetLimits? limits,
        NativeGeometryStatistics? statistics = null) => new()
        {
            Schema = schema,
            RowsPerRowGroup = limits?.RowsPerRowGroup,
            CompressWithZstd = limits?.CompressWithZstd == true,
            OnRowsAppended = statistics is null ? null : statistics.AddSlice,
            OnRowGroupWritten = statistics is null ? null : statistics.CompleteRowGroup,
        };

    private static Schema DocumentedSchema(Schema schema, ArtifactNotes notes)
    {
        schema = WithFileMetadata(schema, notes.FileMetadata);
        var limits = notes.Limits;
        if (limits.RowsPerRowGroup is null && !limits.OrderByBboxHilbert && !limits.CompressWithZstd && limits.MaxArtifactBytes is null)
        {
            return schema;
        }

        var documented = new Dictionary<string, string>
        {
            [RowOrderMetadataKey] = notes.RowOrder,
        };
        if (limits.RowsPerRowGroup is int rowsPerRowGroup)
        {
            documented[RowsPerRowGroupMetadataKey] = rowsPerRowGroup.ToString(CultureInfo.InvariantCulture);
        }

        return WithFileMetadata(schema, documented);
    }

    private static ImmutableArray<Feature> OrderByBboxCenterHilbert(
        ImmutableArray<Feature> features,
        HilbertPass pass,
        CancellationToken cancellationToken = default)
    {
        var (envelopes, extent) = CollectEnvelopes(features, pass, cancellationToken);
        if (extent.IsNull)
        {
            return features;
        }

        return ReorderByKey(features, HilbertKeys(envelopes, extent, cancellationToken));
    }

    private static (Envelope?[] Envelopes, Envelope Extent) CollectEnvelopes(
        ImmutableArray<Feature> features,
        HilbertPass pass,
        CancellationToken cancellationToken)
    {
        var envelopes = new Envelope?[features.Length];
        var extent = new Envelope();
        for (var index = 0; index < features.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (_, envelope, _, _) = ProcessGeometryCore(
                features[index].Geometry, pass.Srid, pass.GeometryLimits, pass.ReturnZ, pass.ReturnM,
                features[index].Id, pass.Logger, encodeWkb: false);
            envelopes[index] = envelope;
            if (HasFiniteEnvelope(envelope))
            {
                extent.ExpandToInclude(envelope);
            }
        }

        return (envelopes, extent);
    }

    private static ulong[] HilbertKeys(Envelope?[] envelopes, Envelope extent, CancellationToken cancellationToken)
    {
        var keys = new ulong[envelopes.Length];
        for (var index = 0; index < envelopes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            keys[index] = HilbertKey(envelopes[index], extent);
        }

        return keys;
    }

    private static ImmutableArray<Feature> ReorderByKey(ImmutableArray<Feature> features, ulong[] keys)
    {
        var order = new int[features.Length];
        for (var index = 0; index < order.Length; index++)
        {
            order[index] = index;
        }

        System.Array.Sort(order, (left, right) =>
        {
            var compared = keys[left].CompareTo(keys[right]);
            return compared != 0 ? compared : left.CompareTo(right);
        });

        var ordered = ImmutableArray.CreateBuilder<Feature>(features.Length);
        foreach (var index in order)
        {
            ordered.Add(features[index]);
        }

        return ordered.MoveToImmutable();
    }

    private static ulong HilbertKey(Envelope? envelope, Envelope extent)
    {
        if (!HasFiniteEnvelope(envelope))
        {
            return ulong.MaxValue;
        }

        var centerX = (envelope!.MinX + envelope.MaxX) / 2;
        var centerY = (envelope.MinY + envelope.MaxY) / 2;
        var cells = 1 << HilbertZoom;
        var x = Quantize(centerX, new Axis(extent.MinX, extent.MaxX, cells));
        var y = Quantize(centerY, new Axis(extent.MinY, extent.MaxY, cells));
        return HilbertCurve.XYZToTileId(HilbertZoom, x, y);
    }

    private static int Quantize(double value, Axis axis)
    {
        if (!(axis.Max > axis.Min) || !double.IsFinite(value))
        {
            return 0;
        }

        var span = (value - axis.Min) / (axis.Max - axis.Min);
        if (span <= 0)
        {
            return 0;
        }

        if (span >= 1)
        {
            return axis.Cells - 1;
        }

        return (int)(span * (axis.Cells - 1));
    }

    private static bool HasFiniteEnvelope(Envelope? envelope)
        => envelope is not null && !envelope.IsNull
            && double.IsFinite(envelope.MinX) && double.IsFinite(envelope.MinY)
            && double.IsFinite(envelope.MaxX) && double.IsFinite(envelope.MaxY);
}
