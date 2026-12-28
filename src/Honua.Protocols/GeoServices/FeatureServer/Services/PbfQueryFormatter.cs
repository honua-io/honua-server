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
        var effectiveLimits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            _geometryLimits,
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = geometryPrecision,
                MaxAllowableOffset = maxAllowableOffset,
                GeometrySrid = srid
            });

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
            returnGeometry, effectiveZ, effectiveM, geometryLimits,
            quantizationTransform ?? DefaultTransform(srid), srid)
        {
            ReturnCentroid = options.ReturnCentroid
        };
        if (hasGeometry && (returnGeometry || options.ReturnCentroid))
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
        FeatureEncoding encoding)
    {
        // field 1: attributes (repeated Value messages)
        WriteAttributes(ref writer, feature, encoding.FieldSpecs);

        // field 2: geometry
        if (encoding.ReturnGeometry && feature.Geometry != null)
        {
            WriteGeometry(ref writer, feature.Geometry, encoding);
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

    // PostGIS ST_AsBinary on little-endian hosts returns a 21-byte XY point.
    // Other representations and explicit simplification retain the general geometry path.
    // Point is the default PBF geometry type, and its missing optional Z/M ordinates encode as zero.
    private static (long X, long Y)? QuantizeFastXyPoint(byte[] wkb, FeatureEncoding encoding)
    {
        if (wkb.Length != 21 || wkb[0] != 1 || BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)) != 1
            || encoding.Limits.MaxVerticesPerGeometry <= 0
            || !GeoServicesGeometryConverter.TryReadFastPointGeometry(wkb, encoding.Limits, false, false, out var point))
        {
            return null;
        }

        return (encoding.Transform.QuantizeX(point.X), encoding.Transform.QuantizeY(point.Y));
    }

    private static void WriteGeometry(
        ref ProtobufWriter writer,
        byte[] wkb,
        FeatureEncoding encoding)
    {
        if (QuantizeFastXyPoint(wkb, encoding) is { } xy)
        {
            Span<long> coordinates = stackalloc long[4] { xy.X, xy.Y, 0, 0 };
            var geometryStart = writer.BeginMessage(2);
            writer.WritePackedSInt64(3, coordinates[..(2 + (encoding.ReturnZ ? 1 : 0) + (encoding.ReturnM ? 1 : 0))]);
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

        if (geometry.SRID <= 0 && encoding.Srid > 0)
        {
            geometry.SRID = encoding.Srid;
        }

        if (encoding.Limits != null)
        {
            geometry = GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(geometry, encoding.Limits);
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

        var ordinates = Ordinates.XY
            | (encoding.ReturnZ ? Ordinates.Z : Ordinates.None)
            | (encoding.ReturnM ? Ordinates.M : Ordinates.None);
        var encoder = new PbfCoordinateEncoder(encoding.Transform, ordinates);
        encoder.Encode(geometry);
        var (lengths, coords) = (encoder.Lengths, encoder.Coordinates);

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
        var quantization = encoding.Transform;
        var transform = new ProtobufWriter(64);

        // field 1: quantizeOriginPosition (0 = upperLeft, 1 = lowerLeft).
        if (string.Equals(quantization.OriginPosition, QuantizationTransform.LowerLeft, StringComparison.Ordinal))
        {
            transform.WriteEnum(1, 1);
        }

        // field 2: scale (Scale: xScale=1, yScale=2, mScale=3, zScale=4).
        // Z/M ordinates retain the independent six-decimal default precision when a
        // client supplies an XY quantization transform.
        var ordinateScale = 1.0 / PbfCoordinateEncoder.ZmScale;
        var scaleMsg = new ProtobufWriter(48);
        scaleMsg.WriteDouble(1, quantization.ScaleX);   // xScale
        scaleMsg.WriteDouble(2, quantization.ScaleY);   // yScale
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
        translateMsg.WriteDoubleAlways(1, quantization.TranslateX);        // xTranslate
        translateMsg.WriteDoubleAlways(2, quantization.TranslateY);        // yTranslate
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

    // upperLeft is the published default origin, and published decoders read y as yTranslate - q * yScale whatever
    // origin a response names.
    private static QuantizationTransform DefaultTransform(int srid)
    {
        var cellSize = 1.0 / (GeographicSridClassifier.IsGeographicOrUnlistedGeographicRangeSrid(srid)
            ? DefaultGeographicQuantizationScale
            : DefaultQuantizationScale);
        return new QuantizationTransform(QuantizationTransform.UpperLeft, cellSize, cellSize, TranslateX: 0, TranslateY: 0);
    }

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
