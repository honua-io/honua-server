// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.Options;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed partial class PbfQueryFormatter
{
    // GSR PBF schema version
    private const string PbfVersion = "1.0";

    private const int UnknownGeometryType = 127;

    // Default quantization precision without a client transform: 6 decimal places in projected
    // units and for Z/M ordinates, 9 decimal places of a degree (~0.1 mm) for geographic output.
    private const double DefaultQuantizationScale = 1e6;
    private const double DefaultGeographicQuantizationScale = 1e9;

    private readonly GeometryLimits _geometryLimits;

    public PbfQueryFormatter(IOptions<LimitsOptions> limitsOptions)
    {
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
    }

    // returnCountOnly with f=pbf emits FeatureCollectionPBuffer countResult, not JSON.
    public static (byte[] response, string contentType) FormatCountAsPbf(long count)
    {
        // Schema (github.com/Esri/arcgis-pbf FeatureCollection.proto):
        //   FeatureCollectionPBuffer { string version = 1; QueryResult queryResult = 2; }
        //   QueryResult { oneof Results { ... CountResult countResult = 2; ... } }
        //   CountResult { uint64 count = 1; }
        var countMsg = new ProtobufWriter(16);
        try
        {
            // count is the selected oneof arm, so emit it unconditionally (including 0)
            // to keep the CountResult message present on the wire.
            countMsg.WriteUInt64Always(1, (ulong)Math.Max(count, 0));

            var queryResult = new ProtobufWriter(countMsg.Position + 8);
            try
            {
                queryResult.WriteMessage(2, ref countMsg);

                var outer = new ProtobufWriter(queryResult.Position + 16);
                try
                {
                    outer.WriteString(1, PbfVersion);
                    outer.WriteMessage(2, ref queryResult);
                    return (outer.ToArrayAndDispose(), "application/x-protobuf");
                }
                finally
                {
                    outer.Dispose();
                }
            }
            finally
            {
                queryResult.Dispose();
            }
        }
        finally
        {
            countMsg.Dispose();
        }
    }

    // returnIdsOnly with f=pbf emits FeatureCollectionPBuffer idsResult, not JSON.
    public static (byte[] response, string contentType) FormatIdsAsPbf(
        string objectIdFieldName,
        ReadOnlySpan<long> objectIds)
    {
        // Schema (github.com/Esri/arcgis-pbf FeatureCollection.proto):
        //   QueryResult { oneof Results { ... ObjectIdsResult idsResult = 3; ... } }
        //   ObjectIdsResult { string objectIdFieldName = 1; ServerGens serverGens = 2;
        //                     repeated uint64 objectIds = 3 [packed = true]; }
        var idsMsg = new ProtobufWriter(objectIds.Length * 4 + 32);
        try
        {
            idsMsg.WriteString(1, objectIdFieldName);
            // Packed uint64 uses the same bits as an unchecked cast of each signed ID.
            idsMsg.WritePackedUInt64(3, MemoryMarshal.Cast<long, ulong>(objectIds));

            var queryResult = new ProtobufWriter(idsMsg.Position + 8);
            try
            {
                queryResult.WriteMessage(3, ref idsMsg);

                var outer = new ProtobufWriter(queryResult.Position + 16);
                try
                {
                    outer.WriteString(1, PbfVersion);
                    outer.WriteMessage(2, ref queryResult);
                    return (outer.ToArrayAndDispose(), "application/x-protobuf");
                }
                finally
                {
                    outer.Dispose();
                }
            }
            finally
            {
                queryResult.Dispose();
            }
        }
        finally
        {
            idsMsg.Dispose();
        }
    }

    // returnExtentOnly with f=pbf emits FeatureCollectionPBuffer extentCountResult, not JSON.
    public static (byte[] response, string contentType) FormatExtentAsPbf(
        double xmin,
        double ymin,
        double xmax,
        double ymax,
        int wkid,
        long count)
    {
        // Schema (github.com/Esri/arcgis-pbf FeatureCollection.proto):
        //   QueryResult { oneof Results { ... ExtentCountResult extentCountResult = 4; } }
        //   ExtentCountResult { Envelope extent = 1; optional uint64 count = 2; }
        //   Envelope { double XMin = 1; double YMin = 2; double XMax = 3; double YMax = 4;
        //              SpatialReference SpatialReference = 5; }
        var envelope = new ProtobufWriter(64);
        try
        {
            envelope.WriteDoubleAlways(1, xmin);
            envelope.WriteDoubleAlways(2, ymin);
            envelope.WriteDoubleAlways(3, xmax);
            envelope.WriteDoubleAlways(4, ymax);

            var sr = new ProtobufWriter(16);
            sr.WriteUInt32(1, (uint)wkid);
            sr.WriteUInt32(2, (uint)wkid);
            envelope.WriteMessage(5, ref sr);
            sr.Dispose();

            var extentMsg = new ProtobufWriter(envelope.Position + 16);
            try
            {
                extentMsg.WriteMessage(1, ref envelope);
                extentMsg.WriteUInt64Always(2, (ulong)Math.Max(count, 0));

                var queryResult = new ProtobufWriter(extentMsg.Position + 8);
                try
                {
                    queryResult.WriteMessage(4, ref extentMsg);

                    var outer = new ProtobufWriter(queryResult.Position + 16);
                    try
                    {
                        outer.WriteString(1, PbfVersion);
                        outer.WriteMessage(2, ref queryResult);
                        return (outer.ToArrayAndDispose(), "application/x-protobuf");
                    }
                    catch
                    {
                        outer.Dispose();
                        throw;
                    }
                }
                finally
                {
                    queryResult.Dispose();
                }
            }
            finally
            {
                extentMsg.Dispose();
            }
        }
        finally
        {
            envelope.Dispose();
        }
    }

    public static (byte[] response, string contentType) FormatEmptyExtentAsPbf(long count)
    {
        var extentMsg = new ProtobufWriter(16);
        try
        {
            extentMsg.WriteUInt64Always(2, (ulong)Math.Max(count, 0));

            var queryResult = new ProtobufWriter(extentMsg.Position + 8);
            try
            {
                queryResult.WriteMessage(4, ref extentMsg);

                var outer = new ProtobufWriter(queryResult.Position + 16);
                try
                {
                    outer.WriteString(1, PbfVersion);
                    outer.WriteMessage(2, ref queryResult);
                    return (outer.ToArrayAndDispose(), "application/x-protobuf");
                }
                finally
                {
                    outer.Dispose();
                }
            }
            finally
            {
                queryResult.Dispose();
            }
        }
        finally
        {
            extentMsg.Dispose();
        }
    }

    public (byte[] response, string contentType) FormatAsPbf(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields,
        QuantizationTransform? quantizationTransform = null,
        int? requestedOutputSrid = null)
    {
        var srid = outputSrid ?? resource.ReadSrid() ?? 4326;
        var effectiveLimits = GeometryOutputProcessor.ForGeometrySrid(
            GeometryOutputProcessor.CreateEffectiveLimits(
                _geometryLimits,
                geometryPrecision,
                maxAllowableOffset,
                forceSimplify: maxAllowableOffset is > 0),
            srid);

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);

        var writer = new ProtobufWriter(result.Items.Length * 256);
        try
        {
            writer.WriteString(1, PbfVersion);
            var queryPosition = writer.BeginMessage(2);
            var featurePosition = writer.BeginMessage(1);
            WriteFeatureResult(
                ref writer,
                result,
                new FeatureHeaderOptions
                {
                    Resource = resource,
                    ObjectIdFieldName = objectIdFieldName,
                    Srid = srid,
                    RequestedOutputSrid = requestedOutputSrid,
                    ReturnGeometry = returnGeometry,
                    ReturnZ = returnZ,
                    ReturnM = returnM,
                    GeometryLimits = effectiveLimits,
                    OutFields = outFields,
                    QuantizationTransform = quantizationTransform
                });
            writer.EndMessage(featurePosition);
            writer.EndMessage(queryPosition);
            return (writer.ToArrayAndDispose(), "application/x-protobuf");
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void WriteFeatureResult(
        ref ProtobufWriter writer,
        QueryResult<Feature> result,
        FeatureHeaderOptions options)
    {
        var encoding = WriteFeatureHeader(ref writer, result, options);
        foreach (var feature in result.Items)
        {
            var message = EncodeFeature(feature, encoding);
            try
            {
                if (message.Length > 0)
                {
                    writer.WriteTag(15, 2);
                    writer.WriteRawVarint((uint)message.Length);
                    writer.WriteRawBytes(message.Buffer.AsSpan(0, message.Length));
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(message.Buffer);
            }
        }
    }

    private static FeatureEncoding WriteFeatureHeader(
        ref ProtobufWriter writer,
        QueryResult<Feature> result,
        FeatureHeaderOptions options)
    {
        var resource = options.Resource;
        var objectIdFieldName = options.ObjectIdFieldName;
        var srid = options.Srid;
        var returnGeometry = options.ReturnGeometry;
        var returnZ = options.ReturnZ;
        var returnM = options.ReturnM;
        var geometryLimits = options.GeometryLimits;
        var outFields = options.OutFields;
        var quantizationTransform = options.QuantizationTransform;
        writer.WriteString(1, objectIdFieldName);

        var geometryType = resource.ReadGeometryType();
        var hasGeometry = geometryType != MetadataV2GeometryType.None || resource.FindPrimaryGeometryField() is not null;
        if (hasGeometry)
        {
            writer.WriteEnum(7, MapPbfGeometryType(geometryType));
        }

        if (hasGeometry)
        {
            var sr = new ProtobufWriter(32);
            sr.WriteUInt32(1, (uint)(options.RequestedOutputSrid ?? srid));
            sr.WriteUInt32(2, (uint)srid);
            writer.WriteMessage(8, ref sr);
            sr.Dispose();
        }

        // hasZ/hasM (fields 10/11) must describe the coordinate stride actually
        // emitted, not the request parameters: decoders read 2/3/4 ordinates per
        // vertex based on these flags, so advertising Z for a 2D layer queried with
        // returnZ=true would garble every subsequent vertex. Derive the effective
        // flags from the data (mirroring the f=json path) and emit a Z/M ordinate
        // for EVERY vertex whenever the corresponding flag is set.
        var (dataHasZ, dataHasM) = DetectZmOrdinates(result.Items);
        var effectiveZ = returnZ && dataHasZ;
        var effectiveM = returnM && dataHasM;

        writer.WriteBool(9, result.HasMoreResults);
        writer.WriteBool(10, effectiveZ);
        writer.WriteBool(11, effectiveM);

        var declaredAttributeFields = resource.SchemaFields
            .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runtimeFields = QueryFormatter.DetectRuntimeFields(result.Items, declaredAttributeFields, objectIdFieldName);
        var queryFields = QueryFormatter.BuildQueryFields(resource, outFields, objectIdFieldName, runtimeFields);
        var encoding = new FeatureEncoding(queryFields, BuildFieldSpecs(queryFields, objectIdFieldName), objectIdFieldName,
            returnGeometry, effectiveZ, effectiveM, geometryLimits, ComputeScale(srid, quantizationTransform),
            quantizationTransform, srid);
        if (hasGeometry && returnGeometry)
        {
            WriteTransform(ref writer, encoding);
        }

        foreach (var field in queryFields)
        {
            var fieldMsg = new ProtobufWriter(64);
            fieldMsg.WriteString(1, field.Name);
            fieldMsg.WriteEnum(2, MapPbfFieldType(field.Type));
            fieldMsg.WriteString(3, field.Alias ?? field.Name);
            writer.WriteMessage(13, ref fieldMsg);
            fieldMsg.Dispose();
        }

        return encoding;
    }

    private readonly record struct PbfFieldSpec
    {
        public required string Name { get; init; }
        public required int Index { get; init; }
        public bool IsObjectId { get; init; }
        public MetadataV2FieldType? TemporalType { get; init; }
    }

    private static PbfFieldSpec[] BuildFieldSpecs(GeoServicesFieldInfo[] fields, string objectIdFieldName)
    {
        var specs = new PbfFieldSpec[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var temporalType = field.Type switch
            {
                "esriFieldTypeDate" => (MetadataV2FieldType?)MetadataV2FieldType.DateTime,
                "esriFieldTypeDateOnly" => MetadataV2FieldType.Date,
                // An exact Decimal field reads as canonical text; the PBF value is a double.
                "esriFieldTypeDouble" => MetadataV2FieldType.Decimal,
                _ => null
            };
            specs[i] = new PbfFieldSpec
            {
                Name = field.Name,
                Index = i,
                IsObjectId = field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase),
                TemporalType = temporalType
            };
        }

        return specs;
    }

    private static void WriteFeature(
        ref ProtobufWriter writer,
        Feature feature,
        PbfFieldSpec[] fieldSpecs,
        bool returnGeometry,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        double scale,
        QuantizationTransform? quantizationTransform,
        int srid = 0)
    {
        // field 1: attributes (repeated Value messages)
        WriteAttributes(ref writer, feature, fieldSpecs);

        // field 2: geometry
        if (returnGeometry && feature.Geometry != null)
        {
            WriteGeometry(ref writer, feature.Geometry, returnZ, returnM, geometryLimits, scale, quantizationTransform, srid);
        }
    }

    private static void WriteAttributes(
        ref ProtobufWriter writer,
        Feature feature,
        PbfFieldSpec[] fieldSpecs)
    {
        var valueMsg = new ProtobufWriter(32);
        try
        {
            for (int i = 0; i < fieldSpecs.Length; i++)
            {
                ref readonly var field = ref fieldSpecs[i];
                if (!feature.Attributes.TryGetValue(field.Name, out var value) && field.IsObjectId)
                {
                    value = feature.Id;
                }

                valueMsg.Reset();

                if (value == null)
                {
                    valueMsg.WriteBool(10, true);
                }
                else
                {
                    if (field.TemporalType is { } temporalType
                        && (temporalType != MetadataV2FieldType.Decimal || value is string)
                        && GeoServicesFieldConventions.TryConvertTemporalValue(value, temporalType, out var converted))
                    {
                        value = converted!;
                    }

                    WriteAttributeValue(ref valueMsg, FeatureAttributeValueNormalizer.NormalizeBoolean(value)!);
                }

                // WriteUInt32 skips zero, but field index 0 is valid;
                // use WriteTag + WriteRawVarint directly
                valueMsg.WriteTag(11, 0);
                valueMsg.WriteRawVarint((uint)field.Index);

                writer.WriteMessage(1, ref valueMsg);
            }
        }
        finally
        {
            valueMsg.Dispose();
        }
    }

    private static void WriteAttributeValue(ref ProtobufWriter writer, object value)
    {
        switch (value)
        {
            case string s:
                writer.WriteStringAlways(1, s);     // string_value
                break;
            case float f:
                writer.WriteFloatAlways(2, f);      // float_value
                break;
            case double d:
                writer.WriteDoubleAlways(3, d);     // double_value
                break;
            case int i:
                writer.WriteSInt32Always(4, i);     // sint_value
                break;
            case uint u:
                writer.WriteUInt32Always(5, u);     // uint_value
                break;
            case long l:
                writer.WriteInt64Always(6, l);      // int64_value
                break;
            case ulong ul:
                writer.WriteUInt64Always(7, ul);    // uint64_value
                break;
            case byte[] bytes:
                writer.WriteBytesAlways(8, bytes);  // bytes_value
                break;
            case ReadOnlyMemory<byte> rom:
                writer.WriteBytesAlways(8, rom.Span); // bytes_value
                break;
            case short s:
                writer.WriteSInt32Always(4, s);
                break;
            case decimal d when d == decimal.Truncate(d) && d is >= 0 and <= ulong.MaxValue:
                writer.WriteUInt64Always(7, (ulong)d);
                break;
            case decimal d when d == decimal.Truncate(d) && d is >= long.MinValue and < 0:
                writer.WriteInt64Always(6, (long)d);
                break;
            case decimal d when d == decimal.Truncate(d):
                writer.WriteStringAlways(1, d.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case decimal d:
                writer.WriteDoubleAlways(3, (double)d);
                break;
            case DateTime dt:
                // GSR PBF encodes dates as int64 milliseconds since epoch. The shared
                // convention handles all DateTimeKind values (the DateTimeOffset(dt, Zero)
                // constructor throws for Local-kind values).
                writer.WriteInt64Always(6, GeoServicesFieldConventions.ToEpochMilliseconds(dt));
                break;
            case DateTimeOffset dto:
                writer.WriteInt64Always(6, dto.ToUnixTimeMilliseconds());
                break;
            case Guid g:
                writer.WriteStringAlways(1, g.ToString());
                break;
            default:
                writer.WriteStringAlways(1, value.ToString());
                break;
        }
    }

    private readonly record struct XyPointScale(GeometryLimits Limits, double Scale, QuantizationTransform? Quantization);

    // PostGIS ST_AsBinary on little-endian hosts returns a 21-byte XY point.
    // Other representations and explicit simplification retain the general geometry path.
    // Point is the default PBF geometry type, and its missing optional Z/M ordinates encode as zero.
    private static (long X, long Y)? QuantizeFastXyPoint(byte[] wkb, XyPointScale scale)
    {
        if (wkb.Length != 21 || wkb[0] != 1 || BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)) != 1
            || scale.Limits.MaxVerticesPerGeometry <= 0
            || !GeoServicesGeometryConverter.TryReadFastPointGeometry(wkb, scale.Limits, false, false, out var point))
        {
            return null;
        }

        return (
            scale.Quantization?.QuantizeX(point.X) ?? (long)Math.Round(point.X * scale.Scale),
            scale.Quantization?.QuantizeY(point.Y) ?? (long)Math.Round(point.Y * scale.Scale));
    }

    private static void WriteGeometry(
        ref ProtobufWriter writer,
        byte[] wkb,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        double scale,
        QuantizationTransform? quantizationTransform,
        int srid = 0)
    {
        if (QuantizeFastXyPoint(wkb, new XyPointScale(geometryLimits, scale, quantizationTransform)) is { } xy)
        {
            Span<long> coordinates = stackalloc long[4] { xy.X, xy.Y, 0, 0 };
            var geometryStart = writer.BeginMessage(2);
            writer.WritePackedSInt64(3, coordinates[..(2 + (returnZ ? 1 : 0) + (returnM ? 1 : 0))]);
            writer.EndMessage(geometryStart);
            return;
        }

        Geometry? geometry;
        try
        {
            geometry = WkbReaderCache.Get().Read(wkb);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return; // Skip unparseable geometry (matches the f=json/f=geojson formatters)
        }

        if (geometry == null || geometry.IsEmpty)
            return;

        if (geometry.SRID <= 0 && srid > 0)
        {
            geometry.SRID = srid;
        }

        if (geometryLimits != null)
        {
            geometry = GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(geometry, geometryLimits);
            if (geometry == null || geometry.IsEmpty)
            {
                return;
            }
        }

        geometry = HomogeneousCollection.Collapse(geometry);
        if (MapNtsGeometryType(geometry) == UnknownGeometryType)
        {
            return;
        }

        var geoMsg = new ProtobufWriter(geometry.NumPoints * 16 + 32);

        // field 1: geometryType
        geoMsg.WriteEnum(1, MapNtsGeometryType(geometry));

        // Encode coordinates as delta-encoded sint64 values
        var (lengths, coords) = EncodeGeometryCoordinates(geometry, scale, returnZ, returnM, quantizationTransform);

        // field 2: lengths (packed uint32)
        if (lengths.Count > 0)
        {
            geoMsg.WritePackedUInt32(2, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(lengths));
        }

        // field 3: coords (packed sint64)
        if (coords.Count > 0)
        {
            geoMsg.WritePackedSInt64(3, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(coords));
        }

        writer.WriteMessage(2, ref geoMsg);
        geoMsg.Dispose();
    }

    private static (List<uint> lengths, List<long> coords) EncodeGeometryCoordinates(
        Geometry geometry,
        double scale,
        bool returnZ,
        bool returnM,
        QuantizationTransform? quantizationTransform)
    {
        var stride = 2 + (returnZ ? 1 : 0) + (returnM ? 1 : 0);
        var lengths = new List<uint>();
        var coords = new List<long>(geometry.NumPoints * stride);
        // The XY scale follows the client transform or the output CRS. the GSR PBF schema
        // carries independent Z/M scales, which keep the six-decimal ordinate precision.
        var ordinateScale = DefaultQuantizationScale;
        long prevX = 0, prevY = 0, prevZ = 0, prevM = 0;

        switch (geometry)
        {
            case Point pt:
                AppendCoordinate(coords, pt.Coordinate, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform);
                break;

            case MultiPoint mp:
                lengths.Add((uint)mp.NumGeometries);
                for (int i = 0; i < mp.NumGeometries; i++)
                {
                    AppendCoordinate(coords, mp.GetGeometryN(i).Coordinate, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform);
                }
                break;

            case LineString ls:
                AppendCoordinateSequence(coords, ls.CoordinateSequence, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform: quantizationTransform);
                lengths.Add((uint)ls.NumPoints);
                break;

            case MultiLineString mls:
                for (int i = 0; i < mls.NumGeometries; i++)
                {
                    var line = (LineString)mls.GetGeometryN(i);
                    lengths.Add((uint)line.NumPoints);
                    // Each path restarts delta encoding from an absolute first vertex.
                    prevX = 0;
                    prevY = 0;
                    prevZ = 0;
                    prevM = 0;
                    AppendCoordinateSequence(coords, line.CoordinateSequence, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform: quantizationTransform);
                }
                break;

            case Polygon poly:
                EncodePolygon(poly, coords, lengths, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform);
                break;

            case MultiPolygon mpoly:
                for (int i = 0; i < mpoly.NumGeometries; i++)
                {
                    EncodePolygon((Polygon)mpoly.GetGeometryN(i), coords, lengths, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM, quantizationTransform);
                }
                break;
        }

        return (lengths, coords);
    }

    private static void EncodePolygon(
        Polygon polygon,
        List<long> coords,
        List<uint> lengths,
        double scale,
        double ordinateScale,
        ref long prevX,
        ref long prevY,
        ref long prevZ,
        ref long prevM,
        bool returnZ,
        bool returnM,
        QuantizationTransform? quantizationTransform)
    {
        // GSR ring convention (mirrors GeoServicesGeometryConverter.BuildRingCoordinates
        // on the f=json path): exterior rings clockwise, holes counter-clockwise in map
        // space. Decoders classify rings purely by winding, so stored CCW exteriors (the
        // common PostGIS orientation) would otherwise render as holes or be dropped.

        // Exterior ring
        var exterior = polygon.ExteriorRing;
        lengths.Add((uint)exterior.NumPoints);
        prevX = 0;
        prevY = 0;
        prevZ = 0;
        prevM = 0;
        AppendCoordinateSequence(
            coords, exterior.CoordinateSequence, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM,
            quantizationTransform: quantizationTransform,
            reverse: ShouldReverseRing(exterior, clockwise: true));

        // Interior rings (holes)
        for (int i = 0; i < polygon.NumInteriorRings; i++)
        {
            var ring = polygon.GetInteriorRingN(i);
            lengths.Add((uint)ring.NumPoints);
            prevX = 0;
            prevY = 0;
            prevZ = 0;
            prevM = 0;
            AppendCoordinateSequence(
                coords, ring.CoordinateSequence, scale, ordinateScale, ref prevX, ref prevY, ref prevZ, ref prevM, returnZ, returnM,
                quantizationTransform: quantizationTransform,
                reverse: ShouldReverseRing(ring, clockwise: false));
        }
    }

    // GSR exterior rings are clockwise in map space and holes are the opposite, so a ring is reversed when its orientation disagrees.
    private static bool ShouldReverseRing(LineString ring, bool clockwise)
    {
        if (ring.NumPoints < 4)
        {
            return false;
        }

        var isCcw = Orientation.IsCCW(ring.CoordinateSequence);
        return clockwise == isCcw;
    }

    private static void AppendCoordinate(
        List<long> coords,
        Coordinate coord,
        double scale,
        double ordinateScale,
        ref long prevX,
        ref long prevY,
        ref long prevZ,
        ref long prevM,
        bool returnZ,
        bool returnM,
        QuantizationTransform? quantizationTransform)
    {
        long x = quantizationTransform?.QuantizeX(coord.X) ?? (long)Math.Round(coord.X * scale);
        long y = quantizationTransform?.QuantizeY(coord.Y) ?? (long)Math.Round(coord.Y * scale);
        coords.Add(x - prevX);
        coords.Add(y - prevY);
        prevX = x;
        prevY = y;

        // When the Z/M flags are set every vertex must carry the ordinate, otherwise
        // the decoder's stride no longer matches hasZ/hasM and the stream garbles.
        if (returnZ)
        {
            var z = double.IsNaN(coord.Z) ? 0d : coord.Z;
            var qz = (long)Math.Round(z * ordinateScale);
            coords.Add(qz - prevZ);
            prevZ = qz;
        }

        if (returnM)
        {
            var m = double.IsNaN(coord.M) ? 0d : coord.M;
            var qm = (long)Math.Round(m * ordinateScale);
            coords.Add(qm - prevM);
            prevM = qm;
        }
    }

    private static void AppendCoordinateSequence(
        List<long> coords,
        CoordinateSequence sequence,
        double scale,
        double ordinateScale,
        ref long prevX,
        ref long prevY,
        ref long prevZ,
        ref long prevM,
        bool returnZ,
        bool returnM,
        QuantizationTransform? quantizationTransform = null,
        bool reverse = false)
    {
        for (int index = 0; index < sequence.Count; index++)
        {
            var i = reverse ? sequence.Count - 1 - index : index;
            long x = quantizationTransform?.QuantizeX(sequence.GetX(i)) ?? (long)Math.Round(sequence.GetX(i) * scale);
            long y = quantizationTransform?.QuantizeY(sequence.GetY(i)) ?? (long)Math.Round(sequence.GetY(i) * scale);
            coords.Add(x - prevX);
            coords.Add(y - prevY);
            prevX = x;
            prevY = y;

            if (returnZ)
            {
                var z = sequence.HasZ ? sequence.GetZ(i) : double.NaN;
                if (double.IsNaN(z))
                {
                    z = 0d;
                }

                var qz = (long)Math.Round(z * ordinateScale);
                coords.Add(qz - prevZ);
                prevZ = qz;
            }

            if (returnM)
            {
                var m = sequence.HasM ? sequence.GetOrdinate(i, Ordinate.M) : double.NaN;
                if (double.IsNaN(m))
                {
                    m = 0d;
                }

                var qm = (long)Math.Round(m * ordinateScale);
                coords.Add(qm - prevM);
                prevM = qm;
            }
        }
    }

    private static (bool HasZ, bool HasM) DetectZmOrdinates(ImmutableArray<Feature> features)
    {
        var hasZ = false;
        var hasM = false;
        foreach (var wkb in features.Select(static feature => feature.Geometry))
        {
            if (wkb is not { Length: >= 5 })
            {
                continue;
            }

            var type = wkb[0] == 1
                ? BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(wkb.AsSpan(1, 4));

            // EWKB flags
            hasZ |= (type & 0x80000000u) != 0;
            hasM |= (type & 0x40000000u) != 0;

            // ISO SQL/MM type offsets: +1000 = Z, +2000 = M, +3000 = ZM
            var isoDimension = (type & 0xFFFFu) / 1000u;
            hasZ |= isoDimension is 1 or 3;
            hasM |= isoDimension is 2 or 3;

            if (hasZ && hasM)
            {
                break;
            }
        }

        return (hasZ, hasM);
    }

    private static void WriteTransform(ref ProtobufWriter writer, FeatureEncoding encoding)
    {
        var hasZ = encoding.ReturnZ;
        var hasM = encoding.ReturnM;
        var quantizationTransform = encoding.Transform;
        var scaleX = quantizationTransform?.ScaleX ?? 1.0 / encoding.Scale;
        var scaleY = quantizationTransform?.ScaleY ?? 1.0 / encoding.Scale;
        var translateX = quantizationTransform?.TranslateX ?? 0.0;
        var translateY = quantizationTransform?.TranslateY ?? 0.0;
        var transform = new ProtobufWriter(64);

        // field 1: quantizeOriginPosition (0 = upperLeft, 1 = lowerLeft).
        // With no client transform, coordinates are encoded as y = round(Y * scale) and
        // translate 0. GSR decodes upperLeft as translateY - q * scale, which mirrors
        // that positive Y. Declare lowerLeft so the same encoding decodes unchanged.
        if (quantizationTransform is null
            || string.Equals(quantizationTransform.OriginPosition, QuantizationTransform.LowerLeft, StringComparison.Ordinal))
        {
            transform.WriteEnum(1, 1);
        }

        // field 2: scale (Scale: xScale=1, yScale=2, mScale=3, zScale=4).
        // Z/M ordinates retain the independent six-decimal default precision when a
        // client supplies an XY quantization transform.
        var ordinateScale = 1.0 / DefaultQuantizationScale;
        var scaleMsg = new ProtobufWriter(48);
        scaleMsg.WriteDouble(1, scaleX);   // xScale
        scaleMsg.WriteDouble(2, scaleY);   // yScale
        if (hasM)
        {
            scaleMsg.WriteDouble(3, ordinateScale);   // mScale
        }
        if (hasZ)
        {
            scaleMsg.WriteDouble(4, ordinateScale);   // zScale
        }
        transform.WriteMessage(2, ref scaleMsg);
        scaleMsg.Dispose();

        // field 3: translate (Translate: xTranslate=1, yTranslate=2, mTranslate=3,
        // zTranslate=4), all zero. Forced writes keep the Translate message non-empty
        // so it is present on the wire for decoders that dereference it directly.
        var translateMsg = new ProtobufWriter(48);
        translateMsg.WriteDoubleAlways(1, translateX);        // xTranslate
        translateMsg.WriteDoubleAlways(2, translateY);        // yTranslate
        if (hasM)
        {
            translateMsg.WriteDoubleAlways(3, 0.0);    // mTranslate
        }
        if (hasZ)
        {
            translateMsg.WriteDoubleAlways(4, 0.0);    // zTranslate
        }
        transform.WriteMessage(3, ref translateMsg);
        translateMsg.Dispose();

        writer.WriteMessage(12, ref transform);
        transform.Dispose();
    }

    private static double ComputeScale(int srid, QuantizationTransform? quantizationTransform)
        => quantizationTransform is not null
            ? 1.0 / quantizationTransform.ScaleX
            : GeographicSridClassifier.IsGeographicOrUnlistedGeographicRangeSrid(srid)
                ? DefaultGeographicQuantizationScale
                : DefaultQuantizationScale;

    // ── Enum mapping ──────────────────────────────────────────

    private static int MapPbfGeometryType(MetadataV2GeometryType geometryType)
        => geometryType switch
        {
            MetadataV2GeometryType.Point => 0,
            MetadataV2GeometryType.MultiPoint => 1,
            MetadataV2GeometryType.LineString => 2,
            MetadataV2GeometryType.MultiLineString => 2,
            MetadataV2GeometryType.Polygon => 3,
            MetadataV2GeometryType.MultiPolygon => 3,
            _ => UnknownGeometryType
        };

    private static int MapNtsGeometryType(Geometry geometry)
    {
        return geometry switch
        {
            Point => 0,
            MultiPoint => 1,
            LineString => 2,
            MultiLineString => 2,
            Polygon => 3,
            MultiPolygon => 3,
            _ => UnknownGeometryType
        };
    }

    private static int MapPbfFieldType(string? geoServicesType)
    {
        return geoServicesType switch
        {
            "esriFieldTypeSmallInteger" => 0,
            "esriFieldTypeInteger" => 1,
            "esriFieldTypeSingle" => 2,
            "esriFieldTypeDouble" => 3,
            "esriFieldTypeString" => 4,
            "esriFieldTypeDate" => 5,
            "esriFieldTypeOID" => 6,
            "esriFieldTypeGeometry" => 7,
            "esriFieldTypeBlob" => 8,
            "esriFieldTypeGUID" => 10,
            "esriFieldTypeGlobalID" => 11,
            "esriFieldTypeXML" => 12,
            "esriFieldTypeBigInteger" => 13,
            "esriFieldTypeDateOnly" => 14,
            "esriFieldTypeTimeOnly" => 15,
            "esriFieldTypeTimestampOffset" => 16,
            _ => 4 // Default to string
        };
    }
}
