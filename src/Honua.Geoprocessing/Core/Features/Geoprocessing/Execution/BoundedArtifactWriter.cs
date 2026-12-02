// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal static class BoundedArtifactWriter
{
    internal static byte[] WriteFeatureCollection(
        IReadOnlyList<IFeature> features,
        string processId,
        long maxBytes,
        CancellationToken cancellationToken,
        IEnumerable<(string Name, object Value)>? extraMembers = null,
        int srid = 0)
    {
        var extraList = extraMembers as IReadOnlyList<(string Name, object Value)> ?? extraMembers?.ToList();
        var explicitResolvedSrid = ResolveExplicitSrid(srid, extraList);

        var buffer = new LimitedBufferWriter(maxBytes, cancellationToken);
        using (var json = new Utf8JsonWriter(buffer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            json.WriteStartObject();
            json.WriteString("type", "FeatureCollection");
            if (explicitResolvedSrid > 0)
            {
                WriteSpatialReferenceMember(json, explicitResolvedSrid);
            }

            json.WriteString("processId", processId);
            json.WriteNumber("featureCount", features.Count);
            if (extraList is not null)
            {
                foreach (var (name, value) in extraList)
                {
                    json.WritePropertyName(name);
                    GeoJsonArtifactWriter.WriteAttributeValue(json, value);
                }
            }

            json.WritePropertyName("features");
            json.WriteStartArray();
            var encoder = GeoJsonArtifactCodec.CreateWriter();
            var inferredCrs = explicitResolvedSrid > 0 ? null : new FeatureArtifactSpatialReferenceAccumulator();
            foreach (var feature in features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                encoder.Write(json, feature);
                json.Flush();
                inferredCrs?.Add(feature.Geometry);
            }

            json.WriteEndArray();
            if (inferredCrs?.Value is { State: "known", Srid: > 0 } known)
            {
                WriteSpatialReferenceMember(json, known.Srid.Value);
            }

            json.WriteEndObject();
            json.Flush();
        }

        return buffer.ToArray();
    }

    private static void WriteSpatialReferenceMember(Utf8JsonWriter json, int srid)
    {
        json.WritePropertyName(FeatureArtifactSpatialReference.MemberName);
        json.WriteStartObject();
        json.WriteNumber("schemaVersion", FeatureArtifactSpatialReference.SchemaVersion);
        json.WriteString("state", "known");
        json.WriteNumber("srid", srid);
        json.WriteEndObject();
    }

    private static int ResolveExplicitSrid(
        int explicitSrid,
        IReadOnlyList<(string Name, object Value)>? extraMembers)
    {
        if (explicitSrid > 0)
        {
            return explicitSrid;
        }

        if (extraMembers is not null)
        {
            foreach (var (name, value) in extraMembers)
            {
                if (!string.Equals(name, "srid", StringComparison.Ordinal))
                {
                    continue;
                }

                if (value is int intSrid && intSrid > 0)
                {
                    return intSrid;
                }

                if (value is long longSrid && longSrid is > 0 and <= int.MaxValue)
                {
                    return (int)longSrid;
                }
            }
        }

        return 0;
    }

    // Direct IBufferWriter<byte> enforces MaxArtifactBytes and cancellation on every chunk
    // during individual feature serialization instead of buffering a whole feature before flush.
    private sealed class LimitedBufferWriter(long maxBytes, CancellationToken cancellationToken) : IBufferWriter<byte>
    {
        private const int ChunkSliceBytes = 4096;
        private const int WriterMinChunkHint = 16_384;

        private byte[] _buffer = Array.Empty<byte>();
        private int _written;

        public byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();

        public void Advance(int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (count > maxBytes - _written)
            {
                ThrowLimitExceeded();
            }

            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            var length = PrepareSegment(sizeHint);
            return _buffer.AsMemory(_written, length);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            var length = PrepareSegment(sizeHint);
            return _buffer.AsSpan(_written, length);
        }

        private int PrepareSegment(int sizeHint)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var needed = Math.Max(sizeHint, 1);
            var remaining = Math.Max(maxBytes - _written, 0L);
            // Utf8JsonWriter may request up to 6x + 2 bytes per char for worst-case escaping,
            // or a fixed minimum chunk size; reject hints that cannot fit even as 1-byte ASCII.
            var maxHint = remaining > (long.MaxValue - 64L) / 6L
                ? long.MaxValue
                : Math.Max(WriterMinChunkHint, (remaining * 6L) + 64L);
            if (needed > maxHint)
            {
                ThrowLimitExceeded();
            }

            EnsureCapacity(needed);
            var available = _buffer.Length - _written;
            return Math.Min(available, Math.Max(needed, ChunkSliceBytes));
        }

        private void EnsureCapacity(int needed)
        {
            if (_buffer.Length - _written >= needed)
            {
                return;
            }

            var minRequired = checked(_written + needed);
            var target = Math.Max(minRequired, Math.Max(_buffer.Length * 2, ChunkSliceBytes));
            var maxAllowedBuffer = maxBytes > int.MaxValue - WriterMinChunkHint
                ? int.MaxValue
                : Math.Max(minRequired, (int)maxBytes + WriterMinChunkHint);
            Array.Resize(ref _buffer, Math.Min(target, maxAllowedBuffer));
        }

        private void ThrowLimitExceeded() => throw new TransformInputException(
            $"artifact size exceeds configured MaxArtifactBytes={maxBytes}; stopped during serialization. " +
            "Narrow the selection, reduce carried attributes, or raise Geoprocessing:Executors:MaxArtifactBytes, then resubmit.");
    }
}
