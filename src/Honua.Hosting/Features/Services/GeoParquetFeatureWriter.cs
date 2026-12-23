// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Types;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Implementation;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Services;

public static partial class GeoParquetFeatureWriter
{
    public const string CoordinateEpochOutputUnsupportedMessage =
        "GeoParquet coordinate epoch requires finite metadata and output in its storage CRS; epoch-aware CRS transformation is not supported.";

    // Constants for GeoParquet format
    private const string GeometryColumnName = "geometry";

    // GeoParquet 1.1 spatial-pruning covering column (a per-row bounding box) so a reader can
    // skip row groups whose bbox does not intersect a query window without decoding geometry.
    private const string BboxColumnName = "bbox";
    private const string BboxXMinFieldName = "xmin";
    private const string BboxYMinFieldName = "ymin";
    private const string BboxXMaxFieldName = "xmax";
    private const string BboxYMaxFieldName = "ymax";

    private const string LegacyMetadataVersion = "1.1.0";
    private const string NativeGeometryMetadataVersion = "2.0.0";
    private const string GeometryEncoding = "WKB";
    private const string GeoMetadataKey = "geo";
    private const string SphericalEdges = "spherical";

    public const string ContentType = "application/vnd.apache.parquet";

    [ThreadStatic]
    private static WKBReader? _dimensionPreservingWkbReader;

    private static WKBReader DimensionPreservingWkbReader
        => _dimensionPreservingWkbReader ??= new WKBReader(new NtsGeometryServices(PackedCoordinateSequenceFactory.DoubleFactory));

    [ThreadStatic]
    private static WKBWriter? _wkbWriter2D;

    [ThreadStatic]
    private static WKBWriter? _wkbWriter3D;

    public static async Task<(ReadOnlyMemory<byte> response, string contentType)> FormatAsGeoParquetAsync(
        GeoParquetPage page, GeoParquetStreamEncodingOptions options, CancellationToken cancellationToken = default)
    {
        var (payload, contentType) = await FormatAsGeoParquetStreamAsync(page, options, cancellationToken).ConfigureAwait(false);
        await using (payload.ConfigureAwait(false))
        using (var copy = new MemoryStream())
        {
            await payload.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            return (copy.ToArray(), contentType);
        }
    }

    public static async Task<(Stream response, string contentType)> FormatAsGeoParquetStreamAsync(
        GeoParquetPage page, GeoParquetStreamEncodingOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(page.Resource);
        var encodingLimits = options.EncodingLimits ?? new GeoParquetLimits();
        ValidateEncodingLimits(encodingLimits);
        var encoding = new PageEncoding(page.Resource, options with { EncodingLimits = encodingLimits });
        var features = encoding.AdmitAndOrder(page.Result.Items);
        if (features.Length == 0)
        {
            return await CreateEmptyGeoParquetAsync(page.Resource, encoding.Options, cancellationToken).ConfigureAwait(false);
        }

        var layout = encoding.Layout(features);
        var content = new ResponseParquet(layout.Schema, encodingLimits)
        {
            WriteBatches = writer => encoding.WriteBatchesAsync(writer, layout, cancellationToken),
        };
        return (await WriteResponseParquetAsync(content, cancellationToken).ConfigureAwait(false), ContentType);
    }

    private sealed record ResponseParquet(Schema Schema, GeoParquetLimits Limits)
    {
        public Func<ParquetBatchWriter, Task>? WriteBatches { get; init; }
    }

    private static Task<BoundedParquetStream> WriteResponseParquetAsync(ResponseParquet content, CancellationToken cancellationToken)
    {
        var limits = content.Limits;
        var statistics = NativeGeometryStatistics.For(content.Schema, limits);
        BoundedParquetStream stream;
        try
        {
            stream = new BoundedParquetStream(checked((int)OutputByteCap(limits)));
        }
        catch (IOException ex) when (IsStorageFull(ex))
        {
            throw new ServiceUnavailableException(ScratchFullClientMessage, ScratchFullRetryAfterSeconds);
        }

        var writeBatches = content.WriteBatches;
        return WriteEncodedAsync(new ArrowEncode
        {
            Schema = content.Schema,
            WriteBatches = writeBatches is null ? null : writer => writeBatches(new ParquetBatchWriter(writer, limits, statistics)),
            Stream = stream,
            Limits = limits,
            Statistics = statistics,
        }, cancellationToken);
    }

    // Encodes into a caller-supplied spool. A refused budget becomes 413, a full scratch
    // volume becomes a retryable 503, and the spool is disposed on every failure.
    internal static Task<BoundedParquetStream> WriteArrowParquetAsync(
        ArrowParquetBatches content, BoundedParquetStream stream, CancellationToken cancellationToken)
        => WriteEncodedAsync(
            new ArrowEncode { Schema = content.Schema, WriteBatches = content.WriteBatches, Stream = stream }, cancellationToken);

    internal sealed record ArrowParquetBatches(Schema Schema, Func<ArrowParquetFileWriter, Task>? WriteBatches);

    public static List<MetadataV2Field> ResolveSelectedFields(
        MetadataV2Object resource,
        string objectIdFieldName,
        string[]? outFields)
    {
        var includeAllFields = outFields == null || outFields.Length == 0 ||
            (outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal));

        HashSet<string>? requestedFields = null;
        if (!includeAllFields)
        {
            requestedFields = new HashSet<string>(outFields!, StringComparer.OrdinalIgnoreCase)
            {
                objectIdFieldName
            };
        }

        var selectedFields = resource.SchemaFields
            .Where(field => !IsGeometryField(field))
            .Where(field => !field.Hidden)
            .Where(field => includeAllFields || requestedFields!.Contains(field.Name))
            .ToList();

        if (!selectedFields.Any(field => field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase)))
        {
            selectedFields.Insert(0, new MetadataV2Field
            {
                Name = objectIdFieldName,
                Type = MetadataV2FieldType.BigInteger,
                Nullable = false,
                SqlType = "BIGINT"
            });
        }

        return selectedFields;
    }

    private static async Task<(Stream response, string contentType)> CreateEmptyGeoParquetAsync(
        MetadataV2Object resource, GeoParquetStreamEncodingOptions options, CancellationToken cancellationToken)
    {
        var srid = options.OutputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var (schema, _, _, _, _) = BuildSchema(
            resource, options.ObjectIdFieldName, options.ReturnGeometry, options.OutFields, options.OutputSrid, options.Version,
            isEmpty: true, includeCovering: !HasSphericalEdges(resource, srid));

        var encodingLimits = options.EncodingLimits ?? new GeoParquetLimits();
        var includeGeometry = options.ReturnGeometry && resource.HasGeometry();
        var documented = DocumentedSchema(schema, new ArtifactNotes
        {
            FileMetadata = options.FileMetadata,
            Limits = encodingLimits,
            RowOrder = encodingLimits.OrderByBboxHilbert && includeGeometry ? HilbertBboxCenterOrder : SourceOrder,
        });
        return (await WriteResponseParquetAsync(new ResponseParquet(documented, encodingLimits), cancellationToken)
            .ConfigureAwait(false), ContentType);
    }

    private static Schema WithTextObjectId(Schema schema, string objectIdFieldName)
    {
        var fields = schema.FieldsList
            .Select(field => field.Name == objectIdFieldName ? new Field(field.Name, StringType.Default, nullable: false) : field)
            .ToList();
        return new Schema(fields, schema.Metadata);
    }

    private static Schema WithFileMetadata(Schema schema, IReadOnlyDictionary<string, string>? fileMetadata)
    {
        if (fileMetadata is not { Count: > 0 })
        {
            return schema;
        }

        var metadata = new Dictionary<string, string>(schema.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (key, value) in fileMetadata)
        {
            if (!metadata.TryAdd(key, value))
            {
                throw new ArgumentException($"GeoParquet file metadata key '{key}' collides with a key the writer owns.", nameof(fileMetadata));
            }
        }

        return new Schema(schema.FieldsList, metadata);
    }

    private static (Schema schema, List<MetadataV2Field> fieldsToInclude, string objectIdFieldName, string geometryColumnName, string bboxColumnName) BuildSchema(
        MetadataV2Object resource,
        string objectIdFieldName,
        bool returnGeometry,
        string[]? outFields,
        int? outputSrid,
        GeoParquetOutputVersion version,
        IReadOnlyList<(string name, IArrowType type)>? runtimeFields = null,
        IReadOnlyCollection<string>? geometryTypes = null,
        bool isEmpty = false,
        bool includeCovering = true)
    {
        var resolvedFields = ResolveSelectedFields(resource, objectIdFieldName, outFields);

        var fieldsToInclude = resolvedFields
            .Where(f => !f.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var schemaFields = new List<Field>
        {
            new Field(objectIdFieldName, new Int64Type(), false)
        };


        foreach (var field in fieldsToInclude)
        {
            schemaFields.Add(new Field(field.Name, MapToArrowType(field), field.Nullable));
        }

        if (runtimeFields != null)
        {
            var includeAllFields = outFields == null || outFields.Length == 0 ||
                                  (outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal));
            // A row's own object id is written to the object id column, not repeated as an attribute.
            foreach (var (name, type) in runtimeFields.Where(field => !field.name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase)))
            {
                if (includeAllFields || outFields!.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    schemaFields.Add(new Field(name, type, nullable: true));
                }
            }
        }

        var occupiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in schemaFields)
        {
            if (!occupiedNames.Add(field.Name))
            {
                throw new InvalidOperationException($"Cloud-native output contains ambiguous attribute name '{field.Name}'.");
            }
        }
        var geometryColumnName = AllocateGeneratedColumnName(GeometryColumnName, occupiedNames);
        var bboxColumnName = AllocateGeneratedColumnName(BboxColumnName, occupiedNames);
        if (returnGeometry && resource.HasGeometry())
        {
            schemaFields.Insert(1, new Field(geometryColumnName, new BinaryType(), true));
        }

        var srid = outputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var effectiveCovering = includeCovering && !HasSphericalEdges(resource, srid);
        // GeoParquet 1.1 covering bbox column. Declared last; omitted for spherical edges whose arcs bulge past vertices.
        if (effectiveCovering && returnGeometry && resource.HasGeometry())
        {
            schemaFields.Add(new Field(bboxColumnName, CreateBboxStructType(), nullable: true));
        }

        var schema = WithGeoArrowGeometryField(new Schema(schemaFields, BuildGeoParquetMetadata(
            resource, returnGeometry, outputSrid, geometryTypes, isEmpty, geometryColumnName, bboxColumnName, effectiveCovering, version)));
        return (schema, fieldsToInclude, objectIdFieldName, geometryColumnName, bboxColumnName);
    }

    internal static string AllocateGeneratedColumnName(string preferredName, ISet<string> occupiedNames)
    {
        var name = preferredName;
        for (var suffix = 1; !occupiedNames.Add(name); suffix++)
        {
            name = $"{preferredName}_{suffix}";
        }
        return name;
    }

    private static Dictionary<string, string> BuildGeoParquetMetadata(
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        IReadOnlyCollection<string>? geometryTypes,
        bool isEmpty,
        string geometryColumnName,
        string bboxColumnName,
        bool includeCovering,
        GeoParquetOutputVersion version)
    {
        var metadata = new Dictionary<string, string>();

        if (!returnGeometry || !resource.HasGeometry())
        {
            return metadata;
        }

        var srid = outputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var crsProjJson = ResolveGeoParquetCrsProjJson(includeGeometry: true, srid);

        // Mixed is the metadata representation for an untyped PostGIS geometry column.
        // GeoParquet has no catch-all "Geometry" token: unknown geometry types must be []
        // even when the current page happens to contain only one concrete type.
        var geometryTypesPart = isEmpty || resource.ReadGeometryType() == MetadataV2GeometryType.Mixed
            ? "[]"
            : geometryTypes is { Count: > 0 }
                ? SerializeGeometryTypes(geometryTypes)
                : "[]";

        // GeoParquet stores the column CRS as PROJJSON. EPSG:4326 output keeps the default
        // OGC:CRS84 (longitude, latitude) by omitting the `crs` field; a resolvable non-4326
        // SRID emits its authoritative PROJJSON so readers (GDAL/pyproj/GeoPandas) reconstruct
        // the exact CRS. Coordinates in the WKB stay in (x, y) order per the GeoParquet spec,
        // which overrides the CRS axis order, so no coordinate swap is applied.
        var crsPart = crsProjJson is null ? string.Empty : $@",""crs"":{crsProjJson}";
        var coordinateEpoch = ResolveCoordinateEpoch(resource, includeGeometry: true, srid);
        var epochPart = coordinateEpoch.HasValue
            ? $@",""epoch"":{coordinateEpoch.Value.ToString("R", CultureInfo.InvariantCulture)}"
            : string.Empty;

        var isSpherical = HasSphericalEdges(resource, srid);
        var coveringPart = includeCovering && !isSpherical
            ? $@",""covering"":{{""bbox"":{{""{BboxXMinFieldName}"":[""{bboxColumnName}"",""{BboxXMinFieldName}""],""{BboxYMinFieldName}"":[""{bboxColumnName}"",""{BboxYMinFieldName}""],""{BboxXMaxFieldName}"":[""{bboxColumnName}"",""{BboxXMaxFieldName}""],""{BboxYMaxFieldName}"":[""{bboxColumnName}"",""{BboxYMaxFieldName}""]}}}}"
            : string.Empty;
        var edgesPart = isSpherical ? $@",""edges"":""{SphericalEdges}""" : string.Empty;
        var metadataVersion = version == GeoParquetOutputVersion.V2_0 ? NativeGeometryMetadataVersion : LegacyMetadataVersion;
        var geoJson = $@"{{""version"":""{metadataVersion}"",""primary_column"":""{geometryColumnName}"",""columns"":{{""{geometryColumnName}"":{{""encoding"":""{GeometryEncoding}"",""geometry_types"":{geometryTypesPart}{crsPart}{epochPart}{edgesPart}{coveringPart}}}}}}}";

        metadata[GeoMetadataKey] = geoJson;

        return metadata;
    }

    private static bool HasSphericalEdges(MetadataV2Object resource, int srid)
        => resource.HasGeodesicGeometry() && GeographicSridClassifier.IsGeographicSrid(srid);

    private static double? ResolveCoordinateEpoch(MetadataV2Object resource, bool includeGeometry, int outputSrid)
    {
        if (!includeGeometry || resource.Spatial?.StorageCrsCoordinateEpoch is not { } epoch)
        {
            return null;
        }
        if (!double.IsFinite(epoch) || resource.Spatial.StorageCrs?.ResolveSrid() != outputSrid)
        {
            throw new InvalidOperationException(CoordinateEpochOutputUnsupportedMessage);
        }
        return epoch;
    }

    // SerializeGeometryTypes uses Utf8JsonWriter because the shipped server sets JsonSerializerIsReflectionEnabledByDefault false.
    public static string SerializeGeometryTypes(IEnumerable<string> geometryTypes)
    {
        ArgumentNullException.ThrowIfNull(geometryTypes);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var geometryType in geometryTypes.OrderBy(static type => type, StringComparer.Ordinal))
            {
                writer.WriteStringValue(geometryType);
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // GeoArrow still requires EPSG:4326 because it does not emit CRS metadata for any other SRID.
    public static void EnsureSupportedCloudNativeGeometrySrid(bool includeGeometry, int srid, string formatLabel)
    {
        if (!includeGeometry || srid == 4326)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{formatLabel} geometry output only supports EPSG:4326. Requested SRID {srid} cannot be encoded with spec-compliant CRS metadata.");
    }

    // The server has no PROJ library to describe an arbitrary CRS, so a layer CRS without an embedded PROJJSON
    // definition exports in EPSG:4326, and the response states that CRS in its Content-Crs header.
    public static int ResolveDefaultOutputSrid(int layerSrid)
        => layerSrid == SpatialReference.WGS84.Wkid || GeoParquetProjJsonCatalog.IsSupported(layerSrid)
            ? layerSrid
            : SpatialReference.WGS84.Wkid;

    public static string FormatContentCrsHeader(int outputSrid)
        => $"<{new SpatialReference { Wkid = outputSrid }.ToOgcCrsUri()}>";

    // EPSG:4326 omits the CRS field and means OGC:CRS84; any other SRID with no PROJJSON definition throws so the file cannot claim a CRS it cannot describe.
    public static string? ResolveGeoParquetCrsProjJson(bool includeGeometry, int srid)
    {
        // EPSG:4326 is emitted as the GeoParquet default (OGC:CRS84, lon/lat) by omitting `crs`.
        if (!includeGeometry || srid == 4326)
        {
            return null;
        }

        if (GeoParquetProjJsonCatalog.TryGetProjJson(srid, out var projJson))
        {
            return projJson;
        }

        throw new InvalidOperationException(
            $"GeoParquet geometry output for SRID {srid} is not supported: no PROJJSON CRS "
            + "definition is resolvable for this SRID, so the column CRS cannot be encoded "
            + "with spec-compliant metadata. Request EPSG:4326 output, or add the SRID to the "
            + "GeoParquet PROJJSON catalog.");
    }

    public static void EnsureSupportedCloudNativeGeometryMeasures(bool includeGeometry, bool returnM, string formatLabel)
    {
        if (!includeGeometry || !returnM)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{formatLabel} geometry output does not support returnM=true. GeoParquet 1.1.0 only supports XY and XYZ geometries.");
    }

    public static List<(string name, IArrowType type)> DetectRuntimeFields(
        ImmutableArray<Feature> features,
        MetadataV2Object resource)
    {
        var result = new List<(string name, IArrowType type)>();
        if (features.Length == 0) return result;

        var resourceFieldNames = new HashSet<string>(
            resource.SchemaFields.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var seenRuntimeFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var feature in features)
        {
            var attributeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in feature.Attributes)
            {
                if (key.StartsWith("__", StringComparison.Ordinal)) continue;
                if (!attributeNames.Add(key)
                    || (seenRuntimeFields.TryGetValue(key, out var previousName)
                        && !string.Equals(previousName, key, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"Cloud-native output contains ambiguous attribute name '{key}'.");
                }
                if (seenRuntimeFields.Contains(key) || resourceFieldNames.Contains(key)) continue;

                var arrowType = InferArrowTypeFromValue(value);
                if (arrowType == null) continue;

                result.Add((key, arrowType));
                seenRuntimeFields.Add(key);
            }
        }

        return result;
    }

    private static IArrowType? InferArrowTypeFromValue(object? value)
    {
        return value switch
        {
            double => new DoubleType(),
            float => new FloatType(),
            int => new Int32Type(),
            long => new Int64Type(),
            bool => new BooleanType(),
            string => new StringType(),
            DateOnly => new Date32Type(),
            TimeOnly => new Time64Type(TimeUnit.Microsecond),
            TimeSpan => new Time64Type(TimeUnit.Microsecond),
            DateTime => new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc),
            DateTimeOffset => new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc),
            _ => null
        };
    }

    public static string? MapGeometryTypeToGeoParquet(MetadataV2GeometryType geometryType, bool returnZ)
    {
        var baseType = geometryType switch
        {
            MetadataV2GeometryType.Point => "Point",
            MetadataV2GeometryType.LineString => "LineString",
            MetadataV2GeometryType.Polygon => "Polygon",
            MetadataV2GeometryType.MultiPoint => "MultiPoint",
            MetadataV2GeometryType.MultiLineString => "MultiLineString",
            MetadataV2GeometryType.MultiPolygon => "MultiPolygon",
            MetadataV2GeometryType.GeometryCollection => "GeometryCollection",
            _ => null
        };

        return baseType is null ? null : returnZ ? $"{baseType} Z" : baseType;
    }

    // Keep this schema-type switch in sync with the typed array builders that select a builder for the same SQL type strings.
    private static IArrowType MapToArrowType(MetadataV2Field field)
    {
        return ResolveSqlType(field).ToLowerInvariant() switch
        {
            "bigint" or "int8" => new Int64Type(),
            "integer" or "int4" => new Int32Type(),
            "smallint" or "int2" => new Int16Type(),
            "real" or "float4" => new FloatType(),
            "double precision" or "float8" => new DoubleType(),
            "boolean" or "bool" => new BooleanType(),
            "date" => new Date32Type(),
            "time" => new Time64Type(TimeUnit.Microsecond),
            "timestamp" or "timestamptz" or "timestamp with time zone" or "timestamp without time zone" => new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc),
            "bytea" => new BinaryType(),
            "uuid" => new StringType(),
            "json" or "jsonb" => new StringType(),
            var sqlType when sqlType.StartsWith("varchar", StringComparison.OrdinalIgnoreCase) => new StringType(),
            var sqlType when sqlType.StartsWith("char", StringComparison.OrdinalIgnoreCase) => new StringType(),
            var sqlType when sqlType.StartsWith("text", StringComparison.OrdinalIgnoreCase) => new StringType(),
            var sqlType when IsNumericSqlType(sqlType) => MapNumericArrowType(sqlType),
            _ => new StringType()
        };
    }

    private static string ResolveSqlType(MetadataV2Field field)
    {
        if (!string.IsNullOrWhiteSpace(field.SqlType))
        {
            return field.SqlType;
        }

        return field.Type switch
        {
            MetadataV2FieldType.Integer => "INTEGER",
            MetadataV2FieldType.BigInteger => "BIGINT",
            MetadataV2FieldType.Double => "DOUBLE PRECISION",
            MetadataV2FieldType.Decimal => field.Precision is { } precision
                ? (field.Scale is { } scale
                    ? string.Create(CultureInfo.InvariantCulture, $"NUMERIC({precision},{scale})")
                    : string.Create(CultureInfo.InvariantCulture, $"NUMERIC({precision})"))
                : "NUMERIC",
            MetadataV2FieldType.Float => "REAL",
            MetadataV2FieldType.Boolean => "BOOLEAN",
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => "TIMESTAMP WITH TIME ZONE",
            MetadataV2FieldType.Date => "DATE",
            MetadataV2FieldType.Time => "TIME",
            MetadataV2FieldType.Json => "JSONB",
            MetadataV2FieldType.Binary => "BYTEA",
            MetadataV2FieldType.Uuid => "UUID",
            MetadataV2FieldType.Geometry => "GEOMETRY",
            MetadataV2FieldType.Geography => "GEOGRAPHY",
            _ => "TEXT"
        };
    }

    private static bool IsGeometryField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

    private static IArrowArray[] BuildArrays(
        ImmutableArray<Feature> features,
        Schema schema,
        bool returnGeometry,
        BinaryArray? geometryArray,
        StructArray? bboxArray,
        string objectIdFieldName,
        List<MetadataV2Field> fieldsToInclude,
        string geometryColumnName,
        string bboxColumnName,
        ILogger? logger = null)
    {
        var arrays = new List<IArrowArray>();

        foreach (var field in schema.FieldsList)
        {
            if (field.Name == objectIdFieldName)
            {
                arrays.Add(field.DataType is StringType
                    ? BuildObjectIdTextArray(features, objectIdFieldName)
                    : BuildObjectIdArray(features, objectIdFieldName));
            }
            else if (field.Name == geometryColumnName && returnGeometry && geometryArray != null)
            {
                arrays.Add(geometryArray);
            }
            else if (field.Name == bboxColumnName && returnGeometry && bboxArray != null)
            {
                arrays.Add(bboxArray);
            }
            else
            {
                var fieldDef = fieldsToInclude.FirstOrDefault(f => f.Name.Equals(field.Name, StringComparison.OrdinalIgnoreCase));
                if (fieldDef != null)
                {
                    arrays.Add(BuildAttributeArray(features, field.Name, fieldDef, logger));
                }
                else
                {
                    arrays.Add(BuildRuntimeAttributeArray(features, field, logger));
                }
            }
        }

        return arrays.ToArray();
    }

    private static Int64Array BuildObjectIdArray(ImmutableArray<Feature> features, string objectIdFieldName)
    {
        var builder = new Int64Array.Builder();
        foreach (var feature in features)
        {
            builder.Append(ResolveObjectIdValue(feature, objectIdFieldName));
        }
        return builder.Build();
    }

    private static StringArray BuildObjectIdTextArray(ImmutableArray<Feature> features, string objectIdFieldName)
    {
        var builder = new StringArray.Builder();
        foreach (var feature in features)
        {
            builder.Append(feature.Attributes.TryGetValue(objectIdFieldName, out var value) && value is not null
                ? Convert.ToString(value, CultureInfo.InvariantCulture)
                : feature.Id.ToString(CultureInfo.InvariantCulture));
        }
        return builder.Build();
    }

    public static long ResolveObjectIdValue(Feature feature, string objectIdFieldName)
    {
        if (!string.IsNullOrWhiteSpace(objectIdFieldName) &&
            feature.Attributes.TryGetValue(objectIdFieldName, out var value) &&
            TryNormalizeObjectId(value, out var objectId))
        {
            return objectId;
        }

        return feature.Id;
    }

    private static bool TryNormalizeObjectId(object? value, out long objectId)
    {
        objectId = 0;
        switch (value)
        {
            case long number:
                objectId = number;
                return true;
            case int number:
                objectId = number;
                return true;
            case short number:
                objectId = number;
                return true;
            case byte number:
                objectId = number;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var parsed):
                objectId = parsed;
                return true;
            case string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                objectId = parsed;
                return true;
            default:
                return false;
        }
    }

    private static (BinaryArray array, StructArray bbox, string[] geometryTypes) BuildGeometryArray(
        ImmutableArray<Feature> features,
        int outputSrid,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        ILogger? logger = null)
    {
        var builder = new BinaryArray.Builder();
        var xMinBuilder = new DoubleArray.Builder();
        var yMinBuilder = new DoubleArray.Builder();
        var xMaxBuilder = new DoubleArray.Builder();
        var yMaxBuilder = new DoubleArray.Builder();
        var bboxValidity = new ArrowBuffer.BitmapBuilder();
        var bboxNullCount = 0;
        var geometryTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var feature in features)
        {
            var (wkb, envelope, hasZ, geometryType) = ProcessGeometryCore(
                feature.Geometry, outputSrid, geometryLimits, returnZ, returnM, feature.Id, logger);
            if (wkb != null && wkb.Length > 0)
            {
                builder.Append(wkb);
                if (geometryType != null)
                {
                    geometryTypes.Add(geometryType);
                }
            }
            else
            {
                builder.AppendNull();
            }

            if (envelope != null && !envelope.IsNull)
            {
                xMinBuilder.Append(envelope.MinX);
                yMinBuilder.Append(envelope.MinY);
                xMaxBuilder.Append(envelope.MaxX);
                yMaxBuilder.Append(envelope.MaxY);
                bboxValidity.Append(true);
            }
            else
            {
                xMinBuilder.AppendNull();
                yMinBuilder.AppendNull();
                xMaxBuilder.AppendNull();
                yMaxBuilder.AppendNull();
                bboxValidity.Append(false);
                bboxNullCount++;
            }
        }

        var bboxArray = BuildBboxStructArray(
            features.Length,
            xMinBuilder.Build(),
            yMinBuilder.Build(),
            xMaxBuilder.Build(),
            yMaxBuilder.Build(),
            bboxValidity.Build(),
            bboxNullCount);

        return (builder.Build(), bboxArray,
            geometryTypes.OrderBy(static type => type, StringComparer.Ordinal).ToArray());
    }

    private static StructType CreateBboxStructType() => new(new List<Field>
    {
        new Field(BboxXMinFieldName, new DoubleType(), nullable: true),
        new Field(BboxYMinFieldName, new DoubleType(), nullable: true),
        new Field(BboxXMaxFieldName, new DoubleType(), nullable: true),
        new Field(BboxYMaxFieldName, new DoubleType(), nullable: true)
    });

    private static StructArray BuildBboxStructArray(
        int length,
        DoubleArray xMin,
        DoubleArray yMin,
        DoubleArray xMax,
        DoubleArray yMax,
        ArrowBuffer nullBitmap,
        int nullCount)
    {
        var children = new IArrowArray[] { xMin, yMin, xMax, yMax };
        return new StructArray(CreateBboxStructType(), length, children, nullBitmap, nullCount);
    }

    public static object? GetAttributeValue(Feature feature, string fieldName)
    {
        return feature.Attributes.TryGetValue(fieldName, out var value) ? value : null;
    }

    public static (BinaryArray array, string[] geometryTypes) BuildGeoArrowGeometryArray(
        IReadOnlyList<Feature> features,
        int outputSrid,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits)
    {
        ArgumentNullException.ThrowIfNull(features);

        var builder = new BinaryArray.Builder();
        var geometryTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in features)
        {
            var (wkb, _, _, geometryType) = ProcessGeometryCore(
                feature.Geometry, outputSrid, geometryLimits, returnZ, returnM, feature.Id);
            if (wkb != null && wkb.Length > 0)
            {
                builder.Append(wkb);
                if (geometryType != null)
                {
                    geometryTypes.Add(geometryType);
                }
            }
            else
            {
                builder.AppendNull();
            }
        }

        return (builder.Build(),
            geometryTypes.OrderBy(static type => type, StringComparer.Ordinal).ToArray());
    }

    public static byte[]? ProcessGeometry(
        byte[]? geometryBytes,
        int outputSrid,
        GeometryLimits geometryLimits,
        bool returnZ,
        bool returnM,
        long featureId = 0,
        ILogger? logger = null)
    {
        var (wkb, _, _, _) = ProcessGeometryCore(
            geometryBytes, outputSrid, geometryLimits, returnZ, returnM, featureId, logger);
        return wkb;
    }

    private static (byte[]? wkb, Envelope? envelope, bool hasZ, string? geometryType) ProcessGeometryCore(
        byte[]? geometryBytes,
        int outputSrid,
        GeometryLimits geometryLimits,
        bool returnZ,
        bool returnM,
        long featureId = 0,
        ILogger? logger = null,
        bool encodeWkb = true)
    {
        if (geometryBytes == null)
        {
            return (null, null, false, null);
        }

        if (!WkbSridNormalizer.TryGetDeclaredOrdinates(geometryBytes, out var declaredZ, out _))
        {
            throw new InvalidOperationException("Invalid geometry data for export.");
        }

        Geometry? geometry;
        try
        {
            // Packed sequences preserve per-coordinate Z values, including all-NaN Z.
            // Declared dimensions of empty geometries come from the validated WKB above.
            geometry = DimensionPreservingWkbReader.Read(geometryBytes);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            if (logger != null)
            {
                Log.GeoParquetCorruptGeometry(logger, featureId, geometryBytes.Length, ex);
            }

            throw new InvalidOperationException("Invalid geometry data for export.");
        }

        if (geometry == null)
        {
            throw new InvalidOperationException("Invalid geometry data for export.");
        }

        geometry.SRID = outputSrid;
        geometry = GeometryOutputProcessor.ApplyLimits(geometry, geometryLimits);
        if (geometry == null)
        {
            return (null, null, false, null);
        }

        // GeoParquet 1.1.0 only supports XY and XYZ — always strip M values.
        geometry = GeometryOutputProcessor.ApplyDimensionFilter(geometry, returnZ, includeM: false);

        var hasZ = returnZ && declaredZ;
        var writer = GetWkbWriter(hasZ);

        // Envelope of the emitted geometry (output SRID, limits applied) feeds the covering bbox
        // column so the stored bbox exactly matches the WKB. Empty geometries have a null envelope
        // and therefore a null bbox row.
        var envelope = geometry.EnvelopeInternal;
        return (encodeWkb ? writer.Write(geometry) : null, envelope, hasZ, MapGeometryInstanceTypeToGeoParquet(geometry, hasZ));
    }

    private static string? MapGeometryInstanceTypeToGeoParquet(Geometry geometry, bool hasZ)
    {
        var baseType = geometry switch
        {
            Point => "Point",
            LineString => "LineString",
            Polygon => "Polygon",
            MultiPoint => "MultiPoint",
            MultiLineString => "MultiLineString",
            MultiPolygon => "MultiPolygon",
            GeometryCollection => "GeometryCollection",
            _ => null
        };

        return baseType is null ? null : hasZ ? $"{baseType} Z" : baseType;
    }

    // Keep this array-builder switch in sync with the schema-type mapper that declares the Arrow type for the same SQL type strings.
    private static IArrowArray BuildAttributeArray(
        ImmutableArray<Feature> features,
        string fieldName,
        MetadataV2Field fieldDef,
        ILogger? logger = null)
    {
        var sqlType = ResolveSqlType(fieldDef).ToLowerInvariant();
        return sqlType switch
        {
            "bigint" or "int8" => BuildInt64AttributeArray(features, fieldName, logger),
            "integer" or "int4" => BuildInt32AttributeArray(features, fieldName, logger),
            "smallint" or "int2" => BuildInt16AttributeArray(features, fieldName, logger),
            "real" or "float4" => BuildFloatAttributeArray(features, fieldName, logger),
            "double precision" or "float8" => BuildDoubleAttributeArray(features, fieldName, logger),
            "boolean" or "bool" => BuildBooleanAttributeArray(features, fieldName, logger),
            "bytea" => BuildBinaryAttributeArray(features, fieldName, logger),
            "date" => BuildDate32AttributeArray(features, fieldName, logger),
            "time" => BuildTime64AttributeArray(features, fieldName, logger),
            "timestamp" or "timestamptz" or "timestamp with time zone" or "timestamp without time zone" => BuildTimestampAttributeArray(features, fieldName, logger),
            var resolved when IsNumericSqlType(resolved) => MapNumericArrowType(resolved) is Decimal128Type decimalType
                ? BuildDecimal128AttributeArray(features, (fieldName, decimalType), logger)
                : BuildNumericTextAttributeArray(features, fieldName, logger),
            _ => BuildStringAttributeArray(features, fieldName, logger)
        };
    }

    private static void ForEachAttribute(
        ImmutableArray<Feature> features,
        string fieldName,
        Action<object> onValue,
        Action onNull,
        ILogger? logger = null)
    {
        foreach (var feature in features)
        {
            if (feature.Attributes.TryGetValue(fieldName, out var value) && value != null)
            {
                try
                {
                    onValue(value);
                }
                catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentOutOfRangeException)
                {
                    if (logger != null)
                    {
                        Log.GeoParquetConversionFailed(logger, fieldName, value.GetType().Name, ex);
                    }

                    onNull();
                }
            }
            else
            {
                onNull();
            }
        }
    }

    private static Int64Array BuildInt64AttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new Int64Array.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static Int32Array BuildInt32AttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new Int32Array.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToInt32(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static Int16Array BuildInt16AttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new Int16Array.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToInt16(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static FloatArray BuildFloatAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new FloatArray.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToSingle(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static bool IsNumericSqlType(string sqlType)
        => sqlType.StartsWith("numeric", StringComparison.OrdinalIgnoreCase)
            || sqlType.StartsWith("decimal", StringComparison.OrdinalIgnoreCase);

    private static IArrowType MapNumericArrowType(string sqlType)
        => TryParseNumericPrecisionAndScale(sqlType, out var precision, out var scale)
            && precision is >= 1 and <= 28
            && scale >= 0
            && scale <= precision
            ? new Decimal128Type(precision, scale)
            : new StringType();

    private static bool TryParseNumericPrecisionAndScale(string sqlType, out int precision, out int scale)
    {
        precision = 0;
        scale = 0;
        var open = sqlType.IndexOf('(');
        var close = sqlType.IndexOf(')');
        if (open < 0 || close <= open + 1)
        {
            return false;
        }

        var args = sqlType.AsSpan(open + 1, close - open - 1).Trim();
        var comma = args.IndexOf(',');
        if (comma < 0)
        {
            return int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out precision);
        }

        return int.TryParse(args[..comma].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out precision)
            && int.TryParse(args[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out scale);
    }

    private static Decimal128Array BuildDecimal128AttributeArray(
        ImmutableArray<Feature> features,
        (string FieldName, Decimal128Type Type) column,
        ILogger? logger = null)
    {
        var builder = new Decimal128Array.Builder(column.Type);
        ForEachAttribute(
            features,
            column.FieldName,
            v =>
            {
                if (TryConvertToDecimal(v, out var parsed))
                {
                    builder.Append(parsed);
                }
                else
                {
                    builder.AppendNull();
                }
            },
            () => builder.AppendNull(),
            logger);
        return builder.Build();
    }

    private static StringArray BuildNumericTextAttributeArray(
        ImmutableArray<Feature> features,
        string fieldName,
        ILogger? logger = null)
    {
        var builder = new StringArray.Builder();
        ForEachAttribute(
            features,
            fieldName,
            v => builder.Append(v switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
                JsonElement { ValueKind: JsonValueKind.Number } element => element.GetRawText(),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString() ?? string.Empty
            }),
            () => builder.AppendNull(),
            logger);
        return builder.Build();
    }

    private static bool TryConvertToDecimal(object value, out decimal result)
    {
        switch (value)
        {
            case decimal m:
                result = m;
                return true;
            case long l:
                result = l;
                return true;
            case ulong ul:
                result = ul;
                return true;
            case int i:
                result = i;
                return true;
            case short s:
                result = s;
                return true;
            case string text:
                return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out result);
            case JsonElement { ValueKind: JsonValueKind.String } element:
                return decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
            case JsonElement { ValueKind: JsonValueKind.Number } element:
                return decimal.TryParse(element.GetRawText(), NumberStyles.Number, CultureInfo.InvariantCulture, out result);
            default:
                result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
        }
    }

    private static DoubleArray BuildDoubleAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new DoubleArray.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToDouble(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static BooleanArray BuildBooleanAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new BooleanArray.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(Convert.ToBoolean(v, CultureInfo.InvariantCulture)), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static Date32Array BuildDate32AttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new Date32Array.Builder();
        ForEachAttribute(
            features,
            fieldName,
            v =>
            {
                var dateTime = TryConvertDateTimeValue(v);
                if (dateTime.HasValue)
                {
                    builder.Append(dateTime.Value);
                }
                else
                {
                    builder.AppendNull();
                }
            },
            () => builder.AppendNull(),
            logger);
        return builder.Build();
    }

    private static Time64Array BuildTime64AttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        // Time64 has no builder in Apache.Arrow 22. Build the microsecond values as
        // int64, then view that buffer as Time64. PostgreSQL time is microseconds;
        // Time32 cannot store them.
        var builder = new Int64Array.Builder();
        ForEachAttribute(
            features,
            fieldName,
            v =>
            {
                var microseconds = TryConvertTimeMicroseconds(v);
                if (microseconds.HasValue)
                {
                    builder.Append(microseconds.Value);
                }
                else
                {
                    builder.AppendNull();
                }
            },
            () => builder.AppendNull(),
            logger);
        var values = builder.Build();
        return new Time64Array(
            new Time64Type(TimeUnit.Microsecond),
            values.ValueBuffer,
            values.NullBitmapBuffer,
            values.Length,
            values.NullCount,
            values.Offset);
    }

    private static TimestampArray BuildTimestampAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new TimestampArray.Builder(TimeUnit.Microsecond, TimeZoneInfo.Utc);
        ForEachAttribute(
            features,
            fieldName,
            v =>
            {
                var dateTime = TryConvertDateTimeValue(v);
                if (dateTime.HasValue)
                {
                    builder.Append(new DateTimeOffset(dateTime.Value));
                }
                else
                {
                    builder.AppendNull();
                }
            },
            () => builder.AppendNull(),
            logger);
        return builder.Build();
    }

    private static BinaryArray BuildBinaryAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new BinaryArray.Builder();
        ForEachAttribute(features, fieldName,
            v =>
            {
                if (v is byte[] bytes)
                {
                    builder.Append(bytes);
                }
                else if (v is string s)
                {
                    // BYTEA attributes stored in the JSONB column are serialised as base64
                    // strings during JSON round-tripping. Decode them back to bytes.
                    try
                    {
                        builder.Append(Convert.FromBase64String(s));
                    }
                    catch (FormatException ex)
                    {
                        // Not valid base64 — treat as null and log.
                        if (logger != null)
                        {
                            Log.GeoParquetConversionFailed(logger, fieldName, "String(non-base64)", ex);
                        }
                        builder.AppendNull();
                    }
                }
                else
                {
                    builder.AppendNull();
                }
            },
            () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static IArrowArray BuildRuntimeAttributeArray(
        ImmutableArray<Feature> features,
        Field field,
        ILogger? logger = null)
    {
        return field.DataType switch
        {
            DoubleType => BuildDoubleAttributeArray(features, field.Name, logger),
            Decimal128Type decimalType => BuildDecimal128AttributeArray(features, (field.Name, decimalType), logger),
            FloatType => BuildFloatAttributeArray(features, field.Name, logger),
            Int32Type => BuildInt32AttributeArray(features, field.Name, logger),
            Int64Type => BuildInt64AttributeArray(features, field.Name, logger),
            BooleanType => BuildBooleanAttributeArray(features, field.Name, logger),
            BinaryType => BuildBinaryAttributeArray(features, field.Name, logger),
            Date32Type => BuildDate32AttributeArray(features, field.Name, logger),
            Time64Type => BuildTime64AttributeArray(features, field.Name, logger),
            TimestampType => BuildTimestampAttributeArray(features, field.Name, logger),
            _ => BuildStringAttributeArray(features, field.Name, logger)
        };
    }

    private static StringArray BuildStringAttributeArray(ImmutableArray<Feature> features, string fieldName, ILogger? logger = null)
    {
        var builder = new StringArray.Builder();
        ForEachAttribute(features, fieldName, v => builder.Append(v.ToString() ?? string.Empty), () => builder.AppendNull(), logger);
        return builder.Build();
    }

    private static DateTime? TryConvertDateTimeValue(object? value)
    {
        return value switch
        {
            null => null,
            DateTime dateTime => NormalizeDateTime(dateTime),
            DateTimeOffset dateTimeOffset => dateTimeOffset.UtcDateTime,
            DateOnly dateOnly => DateTime.SpecifyKind(dateOnly.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc),
            JsonElement element => TryConvertDateTimeElement(element),
            string stringValue when DateTimeOffset.TryParse(
                stringValue,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedDateTimeOffset) => parsedDateTimeOffset.UtcDateTime,
            string stringValue when DateOnly.TryParse(
                stringValue,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsedDateOnly) => DateTime.SpecifyKind(parsedDateOnly.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc),
            byte byteValue => DateTimeOffset.FromUnixTimeMilliseconds(byteValue).UtcDateTime,
            short shortValue => DateTimeOffset.FromUnixTimeMilliseconds(shortValue).UtcDateTime,
            int intValue => DateTimeOffset.FromUnixTimeMilliseconds(intValue).UtcDateTime,
            long longValue => DateTimeOffset.FromUnixTimeMilliseconds(longValue).UtcDateTime,
            float floatValue => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(floatValue, CultureInfo.InvariantCulture)).UtcDateTime,
            double doubleValue => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(doubleValue, CultureInfo.InvariantCulture)).UtcDateTime,
            decimal decimalValue => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(decimalValue, CultureInfo.InvariantCulture)).UtcDateTime,
            _ => null
        };
    }

    private static long? TryConvertTimeMicroseconds(object? value)
    {
        // One microsecond is 10 ticks. Integer division drops only the 100 ns remainder,
        // which PostgreSQL time does not store.
        const long ticksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;
        return value switch
        {
            null => null,
            TimeOnly timeOnly => timeOnly.Ticks / ticksPerMicrosecond,
            TimeSpan timeSpan => timeSpan.Ticks / ticksPerMicrosecond,
            DateTime dateTime => TimeOnly.FromDateTime(dateTime).Ticks / ticksPerMicrosecond,
            DateTimeOffset dateTimeOffset => TimeOnly.FromDateTime(dateTimeOffset.UtcDateTime).Ticks / ticksPerMicrosecond,
            JsonElement element => TryConvertTimeMicrosecondsElement(element),
            string stringValue when TimeOnly.TryParse(
                stringValue,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsedTimeOnly) => parsedTimeOnly.Ticks / ticksPerMicrosecond,
            string stringValue when TimeSpan.TryParse(
                stringValue,
                CultureInfo.InvariantCulture,
                out var parsedTimeSpan) => parsedTimeSpan.Ticks / ticksPerMicrosecond,
            _ => null
        };
    }

    private static DateTime NormalizeDateTime(DateTime value)
    {
        return value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
    }

    private static DateTime? TryConvertDateTimeElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => TryConvertDateTimeValue(element.GetString()),
            JsonValueKind.Number when element.TryGetInt64(out var milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime,
            JsonValueKind.Number when element.TryGetDouble(out var milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(milliseconds, CultureInfo.InvariantCulture)).UtcDateTime,
            _ => null
        };
    }

    private static long? TryConvertTimeMicrosecondsElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => TryConvertTimeMicroseconds(element.GetString()),
            _ => null
        };
    }

    private static WKBWriter GetWkbWriter(bool emitZ)
    {
        if (emitZ)
        {
            _wkbWriter3D ??= new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false) { Strict = true };
            return _wkbWriter3D;
        }

        _wkbWriter2D ??= new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false) { Strict = true };
        return _wkbWriter2D;
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 7401,
            Level = LogLevel.Warning,
            Message = "GeoParquet conversion failed for field '{FieldName}' (value type: {ValueType}), value treated as null")]
        public static partial void GeoParquetConversionFailed(ILogger logger, string fieldName, string valueType, Exception exception);

        [LoggerMessage(
            EventId = 7402,
            Level = LogLevel.Warning,
            Message = "GeoParquet export: corrupt WKB for feature {FeatureId} ({WkbLength} bytes), geometry treated as null")]
        public static partial void GeoParquetCorruptGeometry(ILogger logger, long featureId, int wkbLength, Exception exception);
    }
}
