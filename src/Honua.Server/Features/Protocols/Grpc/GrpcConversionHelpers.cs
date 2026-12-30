// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Google.Protobuf.Collections;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using DomainDistanceUnit = Honua.Core.Features.FeatureStore.Domain.DistanceUnit;
using DomainSpatialFilter = Honua.Core.Features.FeatureStore.Domain.SpatialFilter;
using DomainSpatialRelationship = Honua.Core.Features.FeatureStore.Domain.SpatialRelationship;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal static partial class GrpcConversionHelpers
{
    internal const int MaxQueryObjectIds = 10_000;

    private static readonly GeometryFactory _geoFactory = new();
    private static readonly GeometryLimits _defaultGeometryLimits = new();

    [ThreadStatic]
    private static WKBReader? _wkbReader;

    private static WKBReader WkbReader => _wkbReader ??= new WKBReader();

    public static int NarrowPagination(long value, string fieldName)
    {
        if (value is > int.MaxValue or < int.MinValue)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                $"{fieldName} must be between {int.MinValue} and {int.MaxValue}."));
        }

        return (int)value;
    }

    public static FeatureQuery ToFeatureQuery(Proto.QueryFeaturesRequest request, GeometryLimits? geometryLimits = null)
    {
        var selectorCount = (long)request.ObjectIds.Count + request.GlobalIds.Count;
        if (selectorCount > MaxQueryObjectIds)
        {
            throw InvalidArgument(
                $"object_ids and global_ids combined cannot exceed {MaxQueryObjectIds.ToString(CultureInfo.InvariantCulture)} values.");
        }

        var query = new FeatureQuery
        {
            Where = string.IsNullOrEmpty(request.Where) ? null : request.Where,
            ObjectIds = request.ObjectIds.Count > 0
                ? request.ObjectIds.ToImmutableArray()
                : null,
            OutFields = NormalizeOutFields(request.OutFields),
            Offset = NarrowPagination(request.ResultOffsetLong, "result_offset_long") is int o and > 0 ? o : null,
            Limit = NarrowPagination(request.ResultRecordCountLong, "result_record_count_long") is int l and > 0 ? l : null,
            OutputSrid = TryResolveOutputSrid(request.OutSr),
            Distinct = request.ReturnDistinct,
            SpatialFilter = request.SpatialFilter != null
                ? ToSpatialFilter(request.SpatialFilter, geometryLimits)
                : null,
        };

        if (request.OutStatistics.Count > 0)
        {
            query = query with
            {
                OutStatistics = request.OutStatistics
                    .Select(ToStatisticDefinition)
                    .ToImmutableArray()
            };
        }

        if (request.GroupBy.Count > 0)
        {
            query = query with { GroupByFields = request.GroupBy.ToImmutableArray() };
        }

        return query;
    }

    private static ImmutableArray<string>? NormalizeOutFields(RepeatedField<string> outFields)
    {
        if (outFields.Count == 0)
        {
            return null;
        }

        var fields = outFields
            .SelectMany(static field => field.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(static field => field.Length > 0)
            .ToImmutableArray();

        return fields.IsDefaultOrEmpty ||
            fields.Any(static field => string.Equals(field, "*", StringComparison.Ordinal))
                ? null
                : fields;
    }

    public static FeatureEditBatch ToFeatureEditBatch(Proto.ApplyEditsRequest request, GeometryLimits? geometryLimits = null)
    {
        GrpcGlobalIds.EnsureSelectorMode(request);
        var creates = request.Adds.Count == 0
            ? ImmutableArray<Feature>.Empty
            : request.Adds.Select(feature => ToDomainFeature(feature, requireId: false, geometryLimits)).ToImmutableArray();

        var updates = request.Updates.Count == 0
            ? ImmutableArray<Feature>.Empty
            : request.Updates.Select(feature => ToDomainFeature(feature, requireId: !request.UseGlobalIds, geometryLimits)).ToImmutableArray();

        // Global-ID deletes count as deletes for authorization, capabilities and limits now;
        // the placeholders are replaced by resolved object IDs before any read or write.
        var deletes = request.UseGlobalIds
            ? ImmutableArray.CreateRange(Enumerable.Repeat(0L, request.DeleteGlobalIds.Count))
            : request.Deletes.ToImmutableArray();

        return FeatureEditBatch.Create(
            creates: creates,
            updates: updates,
            deletes: deletes,
            rollbackOnFailure: request.RollbackOnFailure,
            useGlobalIds: false);
    }

    public static Proto.ApplyEditsResponse ToProtoApplyEditsResponse(FeatureEditResult result)
    {
        var response = new Proto.ApplyEditsResponse();

        if (!result.CreateResults.IsDefaultOrEmpty)
        {
            response.AddResults.AddRange(result.CreateResults.Select(ToProtoEditResult));
        }

        if (!result.UpdateResults.IsDefaultOrEmpty)
        {
            response.UpdateResults.AddRange(result.UpdateResults.Select(ToProtoEditResult));
        }

        if (!result.DeleteResults.IsDefaultOrEmpty)
        {
            response.DeleteResults.AddRange(result.DeleteResults.Select(ToProtoEditResult));
        }

        if (result.WasRolledBack && (response.AddResults.Count > 0 || response.UpdateResults.Count > 0 || response.DeleteResults.Count > 0))
        {
            response.Error = new Proto.ErrorDetail
            {
                Code = 1000,
                Message = "Operation rolled back.",
                Category = Proto.ErrorCategory.Execution
            };
        }

        return response;
    }

    public static int? TryResolveOutputSrid(Proto.SpatialReference? spatialReference)
    {
        if (spatialReference == null)
        {
            return null;
        }

        if (spatialReference.LatestWkid > 0)
        {
            return spatialReference.LatestWkid;
        }

        if (spatialReference.Wkid > 0)
        {
            return spatialReference.Wkid;
        }

        return null;
    }

    // geometrySrid is the SRID the response geometries are in (out_sr, else the layer's).
    public static GeometryLimits CreateEffectiveGeometryLimits(
        GeometryLimits baseLimits, Proto.QueryFeaturesRequest request, int? geometrySrid = null)
    {
        var precisionOverride = request.GeometryPrecision > 0 ? (int?)request.GeometryPrecision : null;
        var simplifyToleranceOverride = request.MaxAllowableOffset > 0 ? (double?)request.MaxAllowableOffset : null;

        return GeometryOutputProcessor.ForGeometrySrid(
            GeometryOutputProcessor.CreateEffectiveLimits(
                baseLimits,
                precisionOverride,
                simplifyToleranceOverride,
                forceSimplify: simplifyToleranceOverride.HasValue),
            geometrySrid);
    }

    public static Proto.Feature ToProtoFeature(
        Feature feature,
        bool includeGeometry = true,
        GeometryLimits? geometryLimits = null,
        string? objectIdFieldName = null,
        IReadOnlySet<string>? hiddenFields = null,
        IReadOnlyList<MetadataV2Field>? fields = null)
        => ToProtoFeatureWithOptions(
            feature,
            new ProtoFeatureConversionOptions
            {
                IncludeGeometry = includeGeometry,
                GeometryLimits = geometryLimits,
                ObjectIdFieldName = objectIdFieldName,
                HiddenFields = hiddenFields,
                ExactFieldTypes = GrpcTypedValues.BuildExactFieldTypeMap(fields),
                ReadFieldTypes = GrpcTypedValues.BuildReadFieldTypeMap(fields)
            });

    private const string StorageObjectIdColumn = "objectid";

    private static bool IsRepeatedObjectId(string key, object? value, long featureId, string objectIdFieldName)
    {
        if (featureId == 0
            || !(string.Equals(key, objectIdFieldName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, StorageObjectIdColumn, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return value switch
        {
            long number => number == featureId,
            int number => number == featureId,
            short number => number == featureId,
            decimal number => number == featureId,
            string text => long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed == featureId,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } element
                => element.TryGetInt64(out var parsed) && parsed == featureId,
            _ => false,
        };
    }

    public static Proto.FieldDefinition ToProtoField(MetadataV2Field field)
    {
        return new Proto.FieldDefinition
        {
            Name = field.Name,
            FieldType = ToProtoFieldType(field.Type),
            Length = field.Length ?? 0,
            Nullable = field.Nullable,
            // Same display-name precedence as GeoServices REST field metadata
            // (FeatureServerUtilities.V2 / QueryFormatters).
            Alias = field.Alias ?? field.Title ?? field.Name
        };
    }

    public static Proto.SpatialReference ToProtoSpatialReference(SpatialReference sr)
    {
        return new Proto.SpatialReference
        {
            Wkid = sr.Wkid,
            LatestWkid = sr.LatestWkid ?? 0,
            Wkt = sr.Wkt ?? string.Empty
        };
    }

    public static Proto.GeometryType ToProtoGeometryType(MetadataV2GeometryType geometryType)
    {
        return geometryType switch
        {
            MetadataV2GeometryType.Point => Proto.GeometryType.Point,
            MetadataV2GeometryType.MultiPoint => Proto.GeometryType.MultiPoint,
            MetadataV2GeometryType.LineString => Proto.GeometryType.LineString,
            MetadataV2GeometryType.MultiLineString => Proto.GeometryType.MultiLineString,
            MetadataV2GeometryType.Polygon => Proto.GeometryType.Polygon,
            MetadataV2GeometryType.MultiPolygon => Proto.GeometryType.MultiPolygon,
            MetadataV2GeometryType.GeometryCollection => Proto.GeometryType.GeometryCollection,
            MetadataV2GeometryType.None => Proto.GeometryType.None,
            _ => Proto.GeometryType.Unspecified
        };
    }

    public static Proto.Extent ToProtoExtent(FeatureExtent extent, SpatialReference? sr)
    {
        var proto = new Proto.Extent
        {
            Xmin = extent.MinX,
            Ymin = extent.MinY,
            Xmax = extent.MaxX,
            Ymax = extent.MaxY
        };

        if (sr.HasValue)
        {
            proto.SpatialReference = ToProtoSpatialReference(sr.Value);
        }

        return proto;
    }

    private static Proto.AttributeValue ToAttributeValue(object? value, MetadataV2FieldType? fieldType = null)
    {
        if (value is null || fieldType is not { } type)
        {
            return ToPlainAttributeValue(value);
        }

        if (GrpcTypedValues.IsExactWireType(type))
        {
            return ToExactAttributeValue(value, type);
        }

        return type switch
        {
            MetadataV2FieldType.DateTime => ToDateTimeAttributeValue(value) ?? ToPlainAttributeValue(value),
            MetadataV2FieldType.Binary => ToBinaryAttributeValue(value) ?? ToPlainAttributeValue(value),
            _ => ToPlainAttributeValue(value)
        };
    }

    private static Proto.AttributeValue ToExactAttributeValue(object value, MetadataV2FieldType type)
    {
        if (type == MetadataV2FieldType.Json)
        {
            return new Proto.AttributeValue { JsonValue = GrpcJsonValueText.From(value) };
        }

        try
        {
            if (value is string text && type == MetadataV2FieldType.Decimal)
            {
                _ = GrpcTypedValues.ExactDecimal(text);
                return new Proto.AttributeValue { DecimalValue = text };
            }
            if (value is string offsetText)
            {
                _ = GrpcTypedValues.ExactTimestampOffset(offsetText);
                return new Proto.AttributeValue { TimestampOffsetValue = offsetText };
            }
        }
        catch (Exception exception) when (exception is ArgumentException or UnstorableValueException)
        {
            throw StoredExactValueMismatch();
        }
        throw StoredExactValueMismatch();
    }

    private static RpcException StoredExactValueMismatch()
        => new(new Status(StatusCode.FailedPrecondition, "Stored exact value does not match its declared type."));

    private static Proto.AttributeValue ToPlainAttributeValue(object? value) => value switch
    {
        null => new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue },
        string s => new Proto.AttributeValue { StringValue = s },
        int i => new Proto.AttributeValue { Int32Value = i },
        long l => new Proto.AttributeValue { Int64Value = l },
        double d => new Proto.AttributeValue { DoubleValue = d },
        float f => new Proto.AttributeValue { FloatValue = f },
        bool b => new Proto.AttributeValue { BoolValue = b },
        DateTime dt => new Proto.AttributeValue { DatetimeValue = ToUnixMilliseconds(dt) },
        DateTimeOffset dto => new Proto.AttributeValue { DatetimeValue = dto.ToUnixTimeMilliseconds() },
        DateOnly dateOnly => new Proto.AttributeValue { StringValue = GrpcTypedValues.FormatDate(dateOnly) },
        TimeOnly timeOnly => new Proto.AttributeValue { StringValue = GrpcTypedValues.FormatTime(timeOnly) },
        Guid guid => new Proto.AttributeValue { StringValue = guid.ToString("D", CultureInfo.InvariantCulture) },
        JsonElement element => FromJsonElement(element),
        byte[] bytes => new Proto.AttributeValue { BytesValue = ByteString.CopyFrom(bytes) },
        short s => new Proto.AttributeValue { Int32Value = s },
        decimal dec => new Proto.AttributeValue { DoubleValue = (double)dec },
        IFormattable formattable => new Proto.AttributeValue { StringValue = formattable.ToString(null, CultureInfo.InvariantCulture) },
        _ => new Proto.AttributeValue { StringValue = GrpcTypedValues.ToInvariantText(value) },
    };

    private static Proto.AttributeValue FromJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue },
        JsonValueKind.String => new Proto.AttributeValue { StringValue = element.GetString() ?? string.Empty },
        JsonValueKind.Number => FromJsonNumber(element),
        JsonValueKind.True => new Proto.AttributeValue { BoolValue = true },
        JsonValueKind.False => new Proto.AttributeValue { BoolValue = false },
        _ => new Proto.AttributeValue { StringValue = element.GetRawText() },
    };

    private static Proto.AttributeValue FromJsonNumber(JsonElement number)
    {
        if (number.TryGetInt64(out var whole))
        {
            return new Proto.AttributeValue { Int64Value = whole };
        }
        return number.TryGetDouble(out var real)
            ? new Proto.AttributeValue { DoubleValue = real }
            : new Proto.AttributeValue { StringValue = number.GetRawText() };
    }

    // Local times are converted; unspecified ones are stored UTC, as every other read path treats them.
    internal static long ToUnixMilliseconds(DateTime value) => new DateTimeOffset(
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc))
        .ToUnixTimeMilliseconds();

    // Features carry the object ID as their id, so its field is declared unless the caller passes
    // none (distinct rows have no object ID, as on FeatureServer).
    internal static IReadOnlyList<MetadataV2Field> SelectResponseFields(
        IReadOnlyList<MetadataV2Field> schemaFields,
        ImmutableArray<string>? outFields,
        string? objectIdFieldName)
    {
        if (outFields is not { IsDefaultOrEmpty: false } requested)
        {
            return schemaFields;
        }

        var names = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        if (objectIdFieldName is { Length: > 0 })
        {
            names.Add(objectIdFieldName);
        }

        return schemaFields.Where(field => names.Contains(field.Name)).ToArray();
    }

    private static Feature ToDomainFeature(Proto.Feature feature, bool requireId, GeometryLimits? geometryLimits)
    {
        if (feature.AttributeValues.Count > 0)
        {
            throw new ArgumentException("Edits must supply attributes by name; positional attribute_values are not supported.");
        }

        var attributes = feature.Attributes.Count == 0
            ? ImmutableDictionary<string, object?>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            : feature.Attributes.ToImmutableDictionary(
                pair => pair.Key,
                pair => ToDomainAttributeValue(pair.Value),
                StringComparer.OrdinalIgnoreCase);

        var featureId = feature.Id;
        if (featureId <= 0 && requireId && TryResolveFeatureIdFromAttributes(attributes, out var attributeObjectId))
        {
            featureId = attributeObjectId;
        }

        if (requireId && featureId <= 0)
        {
            throw new ArgumentException("Update features must include a positive id (or objectId attribute).");
        }

        var geometry = feature.Geometry == null || feature.Geometry.ShapeCase == Proto.Geometry.ShapeOneofCase.None
            ? null
            : ProtoGeometryToWkb(feature.Geometry, geometryLimits);

        return Feature.Create(featureId, geometry, attributes);
    }

    private static object? ToDomainAttributeValue(Proto.AttributeValue value)
    {
        return value.ValueCase switch
        {
            Proto.AttributeValue.ValueOneofCase.StringValue => value.StringValue,
            Proto.AttributeValue.ValueOneofCase.Int32Value => value.Int32Value,
            Proto.AttributeValue.ValueOneofCase.Int64Value => value.Int64Value,
            Proto.AttributeValue.ValueOneofCase.DoubleValue => value.DoubleValue,
            Proto.AttributeValue.ValueOneofCase.FloatValue => value.FloatValue,
            Proto.AttributeValue.ValueOneofCase.BoolValue => value.BoolValue,
            Proto.AttributeValue.ValueOneofCase.DatetimeValue
                => ExactAttributeValues.ToUtcInstant(value.DatetimeValue) is { } instant
                    ? instant
                    : new UnrepresentableInstant(value.DatetimeValue),
            Proto.AttributeValue.ValueOneofCase.BytesValue => value.BytesValue.ToByteArray(),
            // Validated, then stored as canonical text like every other edit protocol does: the
            // managed writer serializes attributes without DateOnly/TimeOnly converters.
            Proto.AttributeValue.ValueOneofCase.DateValue
                => GrpcTypedValues.FormatDate(GrpcTypedValues.ParseDate(value.DateValue)),
            Proto.AttributeValue.ValueOneofCase.TimeValue
                => GrpcTypedValues.FormatTime(GrpcTypedValues.ParseTime(value.TimeValue)),
            Proto.AttributeValue.ValueOneofCase.TimestampOffsetValue
                => GrpcTypedValues.ExactTimestampOffset(value.TimestampOffsetValue),
            Proto.AttributeValue.ValueOneofCase.DecimalValue => GrpcTypedValues.ExactDecimal(value.DecimalValue),
            Proto.AttributeValue.ValueOneofCase.JsonValue => new GrpcExactValue(MetadataV2FieldType.Json, value.JsonValue),
            Proto.AttributeValue.ValueOneofCase.NullValue => null,
            _ => throw new ArgumentException("Attribute value must set a value case (use null_value to clear a field).")
        };
    }

    private static bool TryResolveFeatureIdFromAttributes(
        ImmutableDictionary<string, object?> attributes,
        out long objectId)
    {
        objectId = 0;

        if (!TryGetAttributeValue(attributes, "objectid", out var raw))
        {
            return false;
        }

        switch (raw)
        {
            case long l when l > 0:
                objectId = l;
                return true;
            case int i when i > 0:
                objectId = i;
                return true;
            case short s when s > 0:
                objectId = s;
                return true;
            case uint ui when ui > 0:
                objectId = ui;
                return true;
            case ulong ul when ul > 0 && ul <= long.MaxValue:
                objectId = (long)ul;
                return true;
            case string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                objectId = parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetAttributeValue(
        ImmutableDictionary<string, object?> attributes,
        string key,
        out object? value)
    {
        if (attributes.TryGetValue(key, out value))
        {
            return true;
        }

        var alternateKey = attributes.Keys.FirstOrDefault(existing =>
            existing.Equals(key, StringComparison.OrdinalIgnoreCase));

        if (alternateKey != null && attributes.TryGetValue(alternateKey, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

    private static Proto.EditResult ToProtoEditResult(EditOperationResult result)
    {
        var proto = new Proto.EditResult
        {
            Success = result.IsSuccess,
            ObjectId = result.ObjectId ?? 0,
            GlobalId = result.GlobalId is { Length: > 0 } globalId ? GrpcGlobalIds.Normalize(globalId) : string.Empty
        };

        // gRPC edits carry no caller precondition, so a failed precondition is always the server's
        // own snapshot guard losing a race with another writer: report it as a concurrent change.
        if (result.IsPreconditionFailure)
        {
            proto.Error = new Proto.ErrorDetail
            {
                Code = EditOperationResult.ConcurrentChangeErrorCode,
                Message = EditOperationResult.ConcurrentChangeMessage,
                Category = Proto.ErrorCategory.Execution
            };
        }
        else if (!result.IsSuccess)
        {
            proto.Error = new Proto.ErrorDetail
            {
                Code = result.IsCommitOutcomeUnknown ? EditOperationResult.CommitOutcomeUnknownErrorCode : result.ErrorCode,
                Message = result.ErrorMessage ?? "Edit operation failed.",
                Category = Proto.ErrorCategory.Execution
            };
        }

        return proto;
    }

    internal static Proto.Geometry ToProtoGeometry(
        byte[] wkb,
        GeometryLimits? geometryLimits,
        CoordinateEncoding encoding = CoordinateEncoding.PerVertex)
    {
        // Without simplification the stored WKB maps straight onto the response geometry.
        if (geometryLimits is not { SimplifyTolerance: > 0 }
            && GrpcWkbProjection.Project(wkb, geometryLimits?.MaxCoordinatePrecision ?? -1, encoding) is { } projected)
        {
            return projected;
        }

        return ToProtoGeometryThroughNts(wkb, geometryLimits, encoding);
    }

    // The general path: decode, apply simplification and precision limits, then project.
    internal static Proto.Geometry ToProtoGeometryThroughNts(
        byte[] wkb,
        GeometryLimits? geometryLimits,
        CoordinateEncoding encoding = CoordinateEncoding.PerVertex)
    {
        var geometry = WkbReader.Read(wkb);
        if (geometryLimits != null)
        {
            geometry = GeometryOutputProcessor.ApplyLimits(geometry, geometryLimits) ?? geometry;
        }

        var proto = new Proto.Geometry();
        if (geometry is Point && geometry.IsEmpty)
        {
            return proto;
        }

        switch (geometry)
        {
            case Point point:
                proto.Point = new Proto.PointGeometry { X = point.X, Y = point.Y };
                if (!double.IsNaN(point.Z))
                    proto.Point.Z = point.Z;
                if (!double.IsNaN(point.M))
                    proto.Point.M = point.M;
                break;

            case MultiPoint multiPoint:
                var mp = new Proto.MultiPointGeometry();
                foreach (var p in multiPoint.Geometries.Cast<Point>())
                {
                    if (p.IsEmpty)
                    {
                        continue;
                    }

                    var pp = new Proto.PointGeometry { X = p.X, Y = p.Y };
                    if (!double.IsNaN(p.Z))
                        pp.Z = p.Z;
                    if (!double.IsNaN(p.M))
                        pp.M = p.M;
                    mp.Points.Add(pp);
                }
                proto.MultiPoint = mp;
                break;

            case LineString lineString:
                var polyline = new Proto.PolylineGeometry();
                polyline.Paths.Add(ToCoordinateSequence(lineString.CoordinateSequence, encoding));
                proto.Polyline = polyline;
                break;

            case MultiLineString multiLineString:
                var mlPoly = new Proto.PolylineGeometry();
                foreach (var ls in multiLineString.Geometries.Cast<LineString>())
                {
                    mlPoly.Paths.Add(ToCoordinateSequence(ls.CoordinateSequence, encoding));
                }
                proto.Polyline = mlPoly;
                break;

            case Polygon polygon:
                var poly = new Proto.PolygonGeometry();
                poly.Rings.Add(ToCoordinateSequence(polygon.ExteriorRing.CoordinateSequence, encoding));
                foreach (var hole in polygon.InteriorRings)
                {
                    poly.Rings.Add(ToCoordinateSequence(hole.CoordinateSequence, encoding));
                }
                proto.Polygon = poly;
                break;

            case MultiPolygon multiPolygon:
                var mpoly = new Proto.MultiPolygonGeometry();
                foreach (var pg in multiPolygon.Geometries.Cast<Polygon>())
                {
                    var polyPart = new Proto.PolygonGeometry();
                    polyPart.Rings.Add(ToCoordinateSequence(pg.ExteriorRing.CoordinateSequence, encoding));
                    foreach (var hole in pg.InteriorRings)
                    {
                        polyPart.Rings.Add(ToCoordinateSequence(hole.CoordinateSequence, encoding));
                    }
                    mpoly.Polygons.Add(polyPart);
                }
                proto.MultiPolygon = mpoly;
                break;

            case GeometryCollection collection:
                TryProjectGeometryCollection(collection, proto, encoding);
                break;
        }

        return proto;
    }

    private static Proto.CoordinateSequence ToCoordinateSequence(
        NetTopologySuite.Geometries.CoordinateSequence coords,
        CoordinateEncoding encoding)
    {
        if (encoding == CoordinateEncoding.PackedOrdinates)
        {
            return GrpcPackedOrdinates.Encode(coords);
        }

        var seq = new Proto.CoordinateSequence { Coords = { Capacity = coords.Count } };
        for (var i = 0; i < coords.Count; i++)
        {
            var c = new Proto.Coordinate
            {
                X = coords.GetX(i),
                Y = coords.GetY(i)
            };
            if (coords.HasZ)
            {
                var z = coords.GetZ(i);
                if (!double.IsNaN(z))
                    c.Z = z;
            }
            if (coords.HasM)
            {
                var m = coords.GetM(i);
                if (!double.IsNaN(m))
                    c.M = m;
            }
            seq.Coords.Add(c);
        }
        return seq;
    }

    private static Proto.FieldType ToProtoFieldType(MetadataV2FieldType fieldType)
    {
        return fieldType switch
        {
            MetadataV2FieldType.String => Proto.FieldType.String,
            MetadataV2FieldType.Integer => Proto.FieldType.Integer,
            MetadataV2FieldType.BigInteger => Proto.FieldType.BigInteger,
            MetadataV2FieldType.Double => Proto.FieldType.Double,
            MetadataV2FieldType.Float => Proto.FieldType.Float,
            MetadataV2FieldType.Boolean => Proto.FieldType.Boolean,
            MetadataV2FieldType.DateTime => Proto.FieldType.DateTime,
            MetadataV2FieldType.Date => Proto.FieldType.Date,
            MetadataV2FieldType.Time => Proto.FieldType.Time,
            MetadataV2FieldType.Decimal => Proto.FieldType.Decimal,
            MetadataV2FieldType.TimestampOffset => Proto.FieldType.TimestampOffset,
            MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography => Proto.FieldType.Geometry,
            MetadataV2FieldType.Json => Proto.FieldType.Json,
            MetadataV2FieldType.Binary => Proto.FieldType.Binary,
            MetadataV2FieldType.Uuid => Proto.FieldType.Uuid,
            _ => Proto.FieldType.Unspecified
        };
    }

    private static DomainSpatialFilter ToSpatialFilter(Proto.SpatialFilter filter, GeometryLimits? geometryLimits)
    {
        // Dropping an unusable filter would answer with every row the caller can read.
        var geometryWkb = filter.Geometry is null ? null : ProtoGeometryToWkb(filter.Geometry, geometryLimits);
        if (geometryWkb is null)
        {
            throw InvalidArgument("spatial_filter.geometry is required when spatial_filter is set.");
        }

        if (!double.IsFinite(filter.Distance) || filter.Distance < 0 || filter.NearestCount < 0)
        {
            throw InvalidArgument("spatial_filter.distance and nearest_count must be finite and not negative.");
        }

        var (distance, distanceUnit) = ToDomainDistance(filter.Distance, filter.DistanceUnit);
        return new DomainSpatialFilter
        {
            Geometry = geometryWkb,
            Srid = ResolveSpatialFilterSrid(filter.SpatialReference),
            SpatialRelationship = ToDomainSpatialRelationship(filter.SpatialRelationship),
            Distance = distance > 0 ? distance : null,
            DistanceUnit = distanceUnit,
            NearestCount = filter.NearestCount > 0 ? filter.NearestCount : null,
            ReturnDistance = filter.ReturnDistance
        };
    }

    private static byte[]? ProtoGeometryToWkb(Proto.Geometry geometry, GeometryLimits? geometryLimits = null)
    {
        var limits = geometryLimits ?? _defaultGeometryLimits;
        EnsureGeometrySizeWithinLimit(geometry.CalculateSize(), limits.MaxGeometrySize);
        var budget = new GeometryDecodeBudget(limits.MaxVerticesPerGeometry);

        Geometry? ntsGeometry = geometry.ShapeCase switch
        {
            Proto.Geometry.ShapeOneofCase.Point => BuildPoint(geometry.Point, budget),
            Proto.Geometry.ShapeOneofCase.Polygon => BuildPolygon(geometry.Polygon, budget),
            Proto.Geometry.ShapeOneofCase.Polyline => BuildPolyline(geometry.Polyline, budget),
            Proto.Geometry.ShapeOneofCase.MultiPoint => BuildMultiPoint(geometry.MultiPoint, budget),
            Proto.Geometry.ShapeOneofCase.MultiPolygon => BuildMultiPolygon(geometry.MultiPolygon, budget),
            _ => null
        };

        if (ntsGeometry == null)
        {
            return null;
        }

        var wkb = GeometryTypeEnforcement.WriteWkb(ntsGeometry);
        EnsureGeometrySizeWithinLimit(wkb.Length, limits.MaxGeometrySize);
        return wkb;
    }

    private static void EnsureGeometrySizeWithinLimit(long sizeBytes, long maxGeometrySize)
    {
        if (maxGeometrySize > 0 && sizeBytes > maxGeometrySize)
        {
            throw InvalidArgument(
                $"Geometry size ({sizeBytes.ToString(CultureInfo.InvariantCulture)} bytes) exceeds Limits:Geometry:MaxGeometrySize ({maxGeometrySize.ToString(CultureInfo.InvariantCulture)} bytes).");
        }
    }

    private static Point BuildPoint(Proto.PointGeometry point, GeometryDecodeBudget budget)
    {
        budget.Consume(1);
        return _geoFactory.CreatePoint(ToCoordinate(point));
    }

    private static Polygon BuildPolygon(Proto.PolygonGeometry poly, GeometryDecodeBudget budget)
    {
        if (poly.Rings.Count == 0)
        {
            return Polygon.Empty;
        }

        var shell = ClosedRing(poly.Rings[0], budget);
        var holes = poly.Rings.Skip(1).Select(ring => ClosedRing(ring, budget)).ToArray();

        return _geoFactory.CreatePolygon(shell, holes);
    }

    // Clients often leave a ring open; repeating its first point closes it as they meant it.
    private static LinearRing ClosedRing(Proto.CoordinateSequence ring, GeometryDecodeBudget budget)
    {
        var coordinates = ToCoordinates(ring, budget);
        if (coordinates.Length > 2 && !coordinates[0].Equals2D(coordinates[^1]))
        {
            budget.Consume(1);
            return _geoFactory.CreateLinearRing([.. coordinates, coordinates[0].Copy()]);
        }

        return _geoFactory.CreateLinearRing(coordinates);
    }

    private static MultiLineString BuildPolyline(Proto.PolylineGeometry polyline, GeometryDecodeBudget budget)
    {
        var lines = polyline.Paths.Select(path => _geoFactory.CreateLineString(ToCoordinates(path, budget)))
            .ToArray();
        return _geoFactory.CreateMultiLineString(lines);
    }

    private static MultiPoint BuildMultiPoint(Proto.MultiPointGeometry mp, GeometryDecodeBudget budget)
    {
        budget.Consume(mp.Points.Count);
        var points = mp.Points.Select(p => _geoFactory.CreatePoint(ToCoordinate(p))).ToArray();
        return _geoFactory.CreateMultiPoint(points);
    }

    private static MultiPolygon BuildMultiPolygon(Proto.MultiPolygonGeometry multiPoly, GeometryDecodeBudget budget)
    {
        var polygons = multiPoly.Polygons.Select(poly => BuildPolygon(poly, budget)).ToArray();
        return _geoFactory.CreateMultiPolygon(polygons);
    }

    // Input sequences may use per-vertex coords or packed ordinates (geospatial.v1 spec).
    // delta_coords needs a CoordinateTransform, which requests do not carry.
    private static Coordinate[] ToCoordinates(Proto.CoordinateSequence sequence, GeometryDecodeBudget budget)
    {
        if (sequence.Coords.Count > 0)
        {
            budget.Consume(sequence.Coords.Count);
            return sequence.Coords.Select(ToCoordinate).ToArray();
        }

        if (sequence.DeltaCoords.Count > 0)
        {
            throw InvalidArgument("delta_coords geometry input is not supported; send coords or packed ordinates.");
        }

        var vertexCount = GrpcPackedOrdinates.CountVertices(sequence);
        budget.Consume(vertexCount);
        return GrpcPackedOrdinates.Decode(sequence, budget.MaxVertices);
    }

    private sealed class GeometryDecodeBudget(int maxVertices)
    {
        private int _vertices;

        public int MaxVertices { get; } = maxVertices;

        public void Consume(int count)
        {
            if (MaxVertices <= 0)
            {
                return;
            }

            if (count > MaxVertices - _vertices)
            {
                throw InvalidArgument(
                    $"Geometry exceeds Limits:Geometry:MaxVerticesPerGeometry ({MaxVertices.ToString(CultureInfo.InvariantCulture)} vertices).");
            }

            _vertices += count;
        }
    }

    internal static RpcException InvalidArgument(string message)
        => new(new Status(StatusCode.InvalidArgument, message));

    private static Coordinate ToCoordinate(Proto.PointGeometry point)
    {
        return CreateCoordinate(point.X, point.Y, point.HasZ, point.Z, point.HasM, point.M);
    }

    private static Coordinate ToCoordinate(Proto.Coordinate coordinateValue)
    {
        return CreateCoordinate(
            coordinateValue.X,
            coordinateValue.Y,
            coordinateValue.HasZ,
            coordinateValue.Z,
            coordinateValue.HasM,
            coordinateValue.M);
    }

    private static Coordinate CreateCoordinate(
        double x,
        double y,
        bool hasZ,
        double z,
        bool hasM,
        double m)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)
            || (hasZ && double.IsInfinity(z))
            || (hasM && double.IsInfinity(m)))
        {
            throw InvalidArgument("Geometry coordinates must be finite numbers.");
        }

        if (hasZ && hasM)
        {
            return new CoordinateZM(x, y, z, m);
        }

        if (hasZ)
        {
            return new CoordinateZ(x, y, z);
        }

        if (hasM)
        {
            return new CoordinateM(x, y, m);
        }

        return new Coordinate(x, y);
    }

    private static int? ResolveSpatialFilterSrid(Proto.SpatialReference? spatialReference)
        => TryResolveOutputSrid(spatialReference);

    private static void TryProjectGeometryCollection(
        GeometryCollection collection,
        Proto.Geometry proto,
        CoordinateEncoding encoding)
    {
        var flattened = FlattenGeometryCollection(collection).ToArray();
        if (flattened.Length == 0)
        {
            return;
        }

        if (flattened.All(static g => g is Point))
        {
            var multiPoint = new Proto.MultiPointGeometry();
            foreach (var point in flattened.Cast<Point>())
            {
                var protoPoint = new Proto.PointGeometry { X = point.X, Y = point.Y };
                if (!double.IsNaN(point.Z))
                {
                    protoPoint.Z = point.Z;
                }

                if (!double.IsNaN(point.M))
                {
                    protoPoint.M = point.M;
                }

                multiPoint.Points.Add(protoPoint);
            }

            proto.MultiPoint = multiPoint;
            return;
        }

        if (flattened.All(static g => g is LineString))
        {
            var polyline = new Proto.PolylineGeometry();
            foreach (var lineString in flattened.Cast<LineString>())
            {
                polyline.Paths.Add(ToCoordinateSequence(lineString.CoordinateSequence, encoding));
            }

            proto.Polyline = polyline;
            return;
        }

        if (flattened.All(static g => g is Polygon))
        {
            var multiPolygon = new Proto.MultiPolygonGeometry();
            foreach (var polygon in flattened.Cast<Polygon>())
            {
                var polygonPart = new Proto.PolygonGeometry();
                polygonPart.Rings.Add(ToCoordinateSequence(polygon.ExteriorRing.CoordinateSequence, encoding));
                foreach (var hole in polygon.InteriorRings)
                {
                    polygonPart.Rings.Add(ToCoordinateSequence(hole.CoordinateSequence, encoding));
                }

                multiPolygon.Polygons.Add(polygonPart);
            }

            proto.MultiPolygon = multiPolygon;
        }
    }

    private static IEnumerable<Geometry> FlattenGeometryCollection(Geometry geometry)
    {
        switch (geometry)
        {
            case Point or LineString or Polygon:
                yield return geometry;
                yield break;
            case MultiPoint multiPoint:
                foreach (var point in multiPoint.Geometries)
                {
                    yield return point;
                }

                yield break;
            case MultiLineString multiLineString:
                foreach (var lineString in multiLineString.Geometries)
                {
                    yield return lineString;
                }

                yield break;
            case MultiPolygon multiPolygon:
                foreach (var polygon in multiPolygon.Geometries)
                {
                    yield return polygon;
                }

                yield break;
            case GeometryCollection nestedCollection:
                foreach (var child in nestedCollection.Geometries.SelectMany(FlattenGeometryCollection))
                {
                    yield return child;
                }

                yield break;
        }
    }

    private static DomainSpatialRelationship ToDomainSpatialRelationship(
        Proto.SpatialRelationship rel)
    {
        return rel switch
        {
            Proto.SpatialRelationship.Intersects => DomainSpatialRelationship.Intersects,
            Proto.SpatialRelationship.Within => DomainSpatialRelationship.Within,
            Proto.SpatialRelationship.Contains => DomainSpatialRelationship.Contains,
            Proto.SpatialRelationship.EnvelopeIntersects => DomainSpatialRelationship.EnvelopeIntersects,
            Proto.SpatialRelationship.Crosses => DomainSpatialRelationship.Crosses,
            Proto.SpatialRelationship.Touches => DomainSpatialRelationship.Touches,
            Proto.SpatialRelationship.Overlaps => DomainSpatialRelationship.Overlaps,
            Proto.SpatialRelationship.Disjoint => DomainSpatialRelationship.Disjoint,
            Proto.SpatialRelationship.Equals => DomainSpatialRelationship.Equals,
            Proto.SpatialRelationship.WithinDistance => DomainSpatialRelationship.WithinDistance,
            Proto.SpatialRelationship.BeyondDistance => DomainSpatialRelationship.BeyondDistance,
            Proto.SpatialRelationship.NearestNeighbor => DomainSpatialRelationship.NearestNeighbor,
            Proto.SpatialRelationship.Unspecified => DomainSpatialRelationship.Intersects,
            _ => throw InvalidArgument($"spatial_filter.spatial_relationship {(int)rel} is not supported.")
        };
    }

    // Units the store has no enum member for are scaled to meters, as the GeoServices builder does.
    private static (double Distance, DomainDistanceUnit Unit) ToDomainDistance(double distance, Proto.DistanceUnit unit)
    {
        return unit switch
        {
            Proto.DistanceUnit.Meters or Proto.DistanceUnit.Unspecified => (distance, DomainDistanceUnit.Meters),
            Proto.DistanceUnit.Feet => (distance, DomainDistanceUnit.Feet),
            Proto.DistanceUnit.Kilometers => (distance, DomainDistanceUnit.Kilometers),
            Proto.DistanceUnit.Miles => (distance, DomainDistanceUnit.Miles),
            Proto.DistanceUnit.SurveyFeet => (distance * MetersPerSurveyFoot, DomainDistanceUnit.Meters),
            Proto.DistanceUnit.NauticalMiles => (distance * MetersPerNauticalMile, DomainDistanceUnit.Meters),
            _ => throw InvalidArgument($"spatial_filter.distance_unit {(int)unit} is not supported.")
        };
    }

    private const double MetersPerSurveyFoot = 1200.0 / 3937.0;
    private const double MetersPerNauticalMile = 1852.0;

    private static StatisticDefinition ToStatisticDefinition(Proto.StatisticDefinition proto)
    {
        return new StatisticDefinition
        {
            OnStatisticField = proto.OnStatisticField,
            StatisticType = proto.StatisticType switch
            {
                Proto.StatisticType.Count => StatisticType.Count,
                Proto.StatisticType.Sum => StatisticType.Sum,
                Proto.StatisticType.Min => StatisticType.Min,
                Proto.StatisticType.Max => StatisticType.Max,
                Proto.StatisticType.Avg => StatisticType.Avg,
                Proto.StatisticType.Stddev => StatisticType.Stddev,
                Proto.StatisticType.Var => StatisticType.Var,
                _ => StatisticType.Count
            },
            OutStatisticFieldName = proto.OutStatisticFieldName
        };
    }
}
