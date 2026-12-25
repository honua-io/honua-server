// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.IO;
using Honua.Core.Features.Infrastructure.Validation;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using Parquet;
using Parquet.File.Values.Primitives;
using Parquet.Schema;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FileImport.Services;

internal static class GeoParquetReader
{
    private const int YieldInterval = 256;
    private const string SphericalEdges = "spherical";

    internal const string UnsupportedEncodingMessage =
        "GeoParquet native geometry encodings are valid GeoParquet 1.1, but this importer supports only WKB geometry encoding.";

    internal const string SphericalEdgesImportedWarning =
        "GeoParquet spherical edges are imported with their vertices unchanged; each edge is stored as a straight "
        + "segment, so a long edge follows a different path than on the sphere, and an edge crossing the antimeridian is split there.";

    internal const string SphericalEdgesNeedGeographicCrsMessage =
        "GeoParquet spherical edges require a geographic CRS such as OGC:CRS84; this file declares a projected or missing CRS.";

    internal const string UnsupportedMultipleGeometryMessage =
        "GeoParquet multiple geometry columns cannot be preserved by this importer; select a single geometry column before importing.";

    // A DATE column holds calendar days; reading it as midnight UTC shows the previous day west of Greenwich.
    private static readonly ParquetOptions DateOnlyDates = new() { UseDateOnlyTypeForDates = true };

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        ImportLimits limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);

        if (!stream.CanSeek)
        {
            throw new InvalidOperationException("GeoParquet reader requires a seekable stream.");
        }

        stream.Position = 0;
        var nativeColumns = ParquetGeospatialSchemaReader.Read(stream);
        using var reader = await CreateReaderAsync(stream, nativeColumns, cancellationToken);
        var geoMeta = ParseGeoMetadata(reader.CustomMetadata, nativeColumns);
        ThrowIfUnsupported(geoMeta);
        var primaryColumn = geoMeta.PrimaryColumn;
        var wkbReader = new WKBReader();
        var schema = reader.Schema;

        // Find geometry column index; exclude all geometry columns from attributes
        var geometryFieldIndex = -1;
        var geometryColumnNames = geoMeta.GeometryColumnNames;
        var attributeFields = new List<(int Index, DataField Field)>();

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i] is DataField df)
            {
                if (string.Equals(df.Name, primaryColumn, StringComparison.Ordinal))
                {
                    geometryFieldIndex = i;
                }
                else if (!geometryColumnNames.Contains(df.Name))
                {
                    attributeFields.Add((i, df));
                }
            }
            // Nested attributes are reassembled from their leaf columns below; scalar columns retain their declared types.
        }

        if (geometryFieldIndex < 0)
        {
            throw new InvalidDataException($"GeoParquet geometry column '{primaryColumn}' not found in schema.");
        }

        // Parquet is a columnar format — Parquet.Net reads all rows of a column within a
        // row group in a single ReadColumnAsync call. The row group is still the natural
        // streaming unit: its column buffers are released before the next group is read.
        var decoded = new GeoParquetDecodedBudget(limits, stream.Length);
        var recordCount = 0;
        for (var rg = 0; rg < reader.RowGroupCount; rg++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rowGroupMetadata = reader.Metadata?.RowGroups[rg];
            await ValidateRowGroupMemoryBudgetAsync(stream, rowGroupMetadata, rg, limits, cancellationToken)
                .ConfigureAwait(false);
            await ParquetDeltaPageBudget.EnsureAsync(new(stream, schema, rowGroupMetadata!) { MaxDecodedBytes = limits.MaxMemoryBytes }, cancellationToken)
                .ConfigureAwait(false);

            var nestedAttributes = await GeoParquetNestedAttributeReader.ReadRowGroupAsync(
                stream, schema.Fields.Where(field => field is not DataField && !geometryColumnNames.Contains(field.Name))
                    .Select(field => field.Name).ToArray(), rg, limits, cancellationToken);
            using var rowGroupReader = reader.OpenRowGroupReader(rg);

            // Read geometry column
            var geometryColumn = await rowGroupReader.ReadColumnAsync(
                (DataField)schema.Fields[geometryFieldIndex], cancellationToken);
            if (geometryColumn.Data is not byte[]?[] geometryData)
            {
                throw new InvalidDataException(
                    $"Geometry column '{primaryColumn}' does not contain binary (WKB) data.");
            }

            // Read attribute columns
            var attributeData = new List<(string Name, Array Data)>();
            foreach (var (index, field) in attributeFields)
            {
                var column = await rowGroupReader.ReadColumnAsync(field, cancellationToken);
                attributeData.Add((field.Name, column.Data));
            }

            var rowCount = geometryData.Length;
            for (var row = 0; row < rowCount; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var attributes = new AttributesTable();
                foreach (var (name, data) in attributeData)
                {
                    var value = data.GetValue(row);
                    decoded.Add(value);
                    attributes.Add(name, ToAttributeValue(value));
                }

                foreach (var (name, values) in nestedAttributes)
                {
                    if (values.Count != geometryData.Length)
                    {
                        throw new InvalidDataException("GeoParquet nested attribute row count does not match the geometry column.");
                    }
                    decoded.Add(values[row]);
                    attributes.Add(name, values[row]);
                }

                NetTopologySuite.Geometries.Geometry? geometry = null;
                var wkbBytes = geometryData[row];
                var declaredZ = false;
                if (wkbBytes != null)
                {
                    decoded.Add(wkbBytes);
                    if (!WkbSridNormalizer.TryGetDeclaredOrdinates(wkbBytes, out declaredZ, out var hasM) || hasM)
                    {
                        throw new InvalidDataException("GeoParquet WKB must contain supported XY or XYZ geometry types; measured, nonlinear, or malformed WKB is not accepted.");
                    }
                    try
                    {
                        BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkbBytes, "GeoParquet WKB geometry");
                        geometry = wkbReader.Read(wkbBytes);
                    }
                    catch (Exception ex) when (ex is ParseException or FormatException or ArgumentException)
                    {
                        throw new InvalidDataException(
                            $"Row {row} in row group {rg} contains invalid WKB geometry data.", ex);
                    }
                }

                yield return new GeoParquetSourceFeature(geometry, attributes)
                {
                    HasDeclaredZ = declaredZ,
                    HasPlanarEdges = geoMeta.IsPlanar
                };

                recordCount++;
                if (recordCount % YieldInterval == 0)
                {
                    await Task.Yield();
                }
            }
        }
    }

    internal static async Task<GeoParquetFileMetadata> ExtractMetadataAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        if (!stream.CanSeek)
        {
            throw new InvalidOperationException("GeoParquet metadata extraction requires a seekable stream.");
        }

        stream.Position = 0;
        var nativeColumns = ParquetGeospatialSchemaReader.Read(stream);
        using var reader = await CreateReaderAsync(stream, nativeColumns, cancellationToken);
        var geoMeta = ParseGeoMetadata(reader.CustomMetadata, nativeColumns);
        var isWkbEncoding = string.Equals(geoMeta.Encoding, "WKB", StringComparison.Ordinal);

        var warnings = new List<string>();

        // Check encoding
        if (!isWkbEncoding)
        {
            warnings.Add($"GeoParquet file uses '{geoMeta.Encoding}' geometry encoding. This importer supports only WKB geometry encoding.");
        }

        // GeoParquet leaves the CRS key optional and implies OGC:CRS84 when absent.
        // We map CRS84 to SRID 4326, which is an axis-order mismatch that silently
        // "just works" for most consumers but can surprise clients that assume
        // EPSG:4326 lat-lon ordering. Surface it so importers can audit their source.
        if (geoMeta.Crs84Implied)
        {
            warnings.Add(
                "GeoParquet file omits 'crs' metadata; defaulting to OGC:CRS84 and storing as SRID 4326. "
                + "OGC:CRS84 is lon-lat while EPSG:4326 is officially lat-lon — downstream clients that "
                + "assume lat-lon order on SRID 4326 may interpret coordinates incorrectly.");
        }

        // Check for multiple geometry columns
        if (geoMeta.GeometryColumnCount > 1)
        {
            warnings.Add(UnsupportedMultipleGeometryMessage);
        }

        if (!geoMeta.IsPlanar)
        {
            warnings.Add(GetUnsupportedEdgesReason(geoMeta) ?? SphericalEdgesImportedWarning);
        }

        var schema = reader.Schema;
        // Verify the exact primary column exists, including valid native nested encodings.
        // Fail fast here instead of deferring to ReadStreamingAsync, which would read
        // attribute columns before discovering the mismatch.
        var hasPrimaryColumn = schema.Fields.Any(field =>
            string.Equals(field.Name, geoMeta.PrimaryColumn, StringComparison.Ordinal));

        if (!hasPrimaryColumn)
        {
            throw new InvalidDataException(
                $"GeoParquet geometry column '{geoMeta.PrimaryColumn}' not found in Parquet schema.");
        }

        var totalRowCount = reader.Metadata?.NumRows ?? 0;
        stream.Position = 0;
        return new GeoParquetFileMetadata(geoMeta.Srid, isWkbEncoding, warnings.ToArray(), totalRowCount, GetUnsupportedReason(geoMeta), geoMeta.CoordinateEpoch, geoMeta.Crs84Implied);
    }

    // The streaming importer batches these same feature instances; semantic facts never enter
    // the user-controlled attribute dictionary, and remain attached when geometry is repaired.
    private sealed class GeoParquetSourceFeature(
        NetTopologySuite.Geometries.Geometry? geometry,
        IAttributesTable attributes) : IFeature, IImportGeometrySource
    {
        private readonly Feature _feature = new(geometry, attributes);
        public NetTopologySuite.Geometries.Geometry? Geometry
        {
            get => _feature.Geometry;
            set => _feature.Geometry = value;
        }
        public NetTopologySuite.Geometries.Envelope? BoundingBox
        {
            get => _feature.BoundingBox;
            set => _feature.BoundingBox = value;
        }
        public IAttributesTable Attributes
        {
            get => _feature.Attributes;
            set => _feature.Attributes = value;
        }
        public bool HasDeclaredZ { get; init; }
        public bool HasDeclaredM => false;
        public bool HasPlanarEdges { get; init; }
    }

    internal sealed record GeoParquetFileMetadata(
        int? Srid,
        bool IsWkbEncoding,
        string[] Warnings,
        long TotalRowCount,
        string? UnsupportedReason,
        double? CoordinateEpoch = null,
        bool Crs84Implied = false);

    private static object? ToAttributeValue(object? value) => value switch
    {
        DateTime timestamp => new DateTimeOffset(timestamp, TimeSpan.Zero),
        Interval interval => ToIsoDuration(interval),
        _ => value,
    };

    // Months, days and milliseconds stay separate because neither a month nor a day has a fixed length. The format
    // stores all three as unsigned numbers.
    private static string ToIsoDuration(Interval interval)
    {
        var months = interval.Months == 0 ? string.Empty : FormattableString.Invariant($"{(uint)interval.Months}M");
        var days = interval.Days == 0 ? string.Empty : FormattableString.Invariant($"{(uint)interval.Days}D");
        var time = interval.Millis == 0 && (months + days).Length > 0
            ? string.Empty
            : FormattableString.Invariant($"T{(uint)interval.Millis / 1000m:0.###}S");
        return $"P{months}{days}{time}";
    }

    private static async Task<ParquetReader> CreateReaderAsync(
        Stream stream, IReadOnlyList<ParquetGeospatialColumn> nativeColumns, CancellationToken cancellationToken)
    {
        try
        {
            var parquet = nativeColumns.Count == 0 ? stream : ParquetNetCompatibleFooter.WithoutGeospatialAnnotations(stream);
            return await ParquetReader.CreateAsync(parquet, DateOnlyDates, leaveStreamOpen: true, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or FormatException or OverflowException or InvalidCastException)
        {
            throw new InvalidDataException("File is not a valid Parquet file.", ex);
        }
    }

    private static GeoParquetMetadata ParseGeoMetadata(
        Dictionary<string, string>? customMetadata,
        IReadOnlyList<ParquetGeospatialColumn> nativeColumns)
    {
        if (customMetadata == null || !customMetadata.TryGetValue("geo", out var geoJson))
        {
            return nativeColumns.Count > 0
                ? BuildNativeOnlyMetadata(nativeColumns, customMetadata)
                : throw new InvalidDataException(
                    "GeoParquet file is missing required 'geo' metadata key and contains no native Parquet GEOMETRY or GEOGRAPHY columns.");
        }

        if (Encoding.UTF8.GetByteCount(geoJson) > 1048576)
        {
            throw new InvalidDataException("GeoParquet 'geo' metadata exceeds the supported byte budget.");
        }

        using var doc = ParseGeoJsonDocument(geoJson);
        try
        {
            return ParseGeoDocument(doc, customMetadata, nativeColumns);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException(
                "GeoParquet 'geo' metadata has unexpected structure (wrong JSON value types).", ex);
        }
    }

    private static JsonDocument ParseGeoJsonDocument(string geoJson)
    {
        try
        {
            return JsonDocument.Parse(geoJson, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("GeoParquet file contains malformed 'geo' metadata JSON.", ex);
        }
    }

    private static GeoParquetMetadata BuildNativeOnlyMetadata(
        IReadOnlyList<ParquetGeospatialColumn> nativeColumns,
        Dictionary<string, string>? customMetadata)
    {
        var primary = nativeColumns[0];
        if (primary.PhysicalType != ParquetGeospatialSchemaReader.ByteArrayPhysicalType)
        {
            throw new InvalidDataException(
                $"Parquet geospatial column '{primary.Name}' must use BYTE_ARRAY (WKB) physical storage.");
        }

        var names = new HashSet<string>(nativeColumns.Select(static column => column.Name), StringComparer.Ordinal);
        var resolvedCrs = GeoParquetCrsResolver.ResolveParquetCrs(primary.Crs, customMetadata);
        var isPlanar = primary.Kind == ParquetGeospatialKind.Geometry;
        var edgeAlgorithm = primary.Kind == ParquetGeospatialKind.Geography
            ? primary.EdgeAlgorithm ?? SphericalEdges
            : "planar";
        return new GeoParquetMetadata
        {
            PrimaryColumn = primary.Name,
            Encoding = "WKB",
            Srid = resolvedCrs.Srid,
            GeometryColumnCount = names.Count,
            GeometryColumnNames = names,
            Crs84Implied = resolvedCrs.Crs84Implied,
            IsPlanar = isPlanar,
            CoordinateEpoch = null,
            EdgeAlgorithm = edgeAlgorithm
        };
    }

    private static GeoParquetMetadata ParseGeoDocument(
        JsonDocument doc,
        Dictionary<string, string> customMetadata,
        IReadOnlyList<ParquetGeospatialColumn> nativeColumns)
    {
        var root = doc.RootElement;
        ValidateUniqueMetadataProperties(root, ["version", "primary_column", "columns"]);
        var version = RequiredString(root, "version");
        var isVersion2 = version == "2.0.0";
        if (!isVersion2 && version is not ("1.0.0" or "1.1.0"))
        {
            throw new NotSupportedException("GeoParquet metadata version is not supported; expected 1.0.0, 1.1.0, or 2.0.0.");
        }

        var primaryColumn = RequiredString(root, "primary_column");
        if (!root.TryGetProperty("columns"u8, out var columns) || columns.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("GeoParquet metadata requires a 'columns' object.");
        }

        ValidateUniqueMetadataProperties(columns);

        var nativeByName = nativeColumns.ToDictionary(static column => column.Name, StringComparer.Ordinal);
        string? encoding = null;
        int? srid = null;
        var geometryColumnNames = new HashSet<string>(StringComparer.Ordinal);
        var crs84Implied = false;
        var isPlanar = true;
        string? edgeAlgorithm = null;
        double? coordinateEpoch = null;
        foreach (var column in columns.EnumerateObject())
        {
            if (!geometryColumnNames.Add(column.Name) || column.Value.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("GeoParquet geometry columns must have unique names and object metadata.");
            }

            ValidateUniqueMetadataProperties(column.Value,
                ["encoding", "geometry_types", "crs", "edges", "orientation", "bbox", "epoch", "covering"]);
            var columnEncoding = isVersion2
                ? ReadVersion2Encoding(column.Value)
                : ReadVersion1Encoding(column.Value, version);
            ValidateGeometryTypes(column.Value);
            var edges = isVersion2
                ? ReadVersion2Edges(column.Value)
                : ReadVersion1Edges(column.Value);
            var columnEpoch = ReadAndValidateEpoch(column.Value);
            ParquetGeospatialColumn? nativeColumn = null;
            if (isVersion2)
            {
                nativeColumn = RequireNativeGeospatialColumn(column.Name, nativeByName);
            }

            if (column.Name == primaryColumn)
            {
                coordinateEpoch = columnEpoch;
                encoding = columnEncoding;
                (isPlanar, edgeAlgorithm) = ResolvePrimaryEdges(column.Name, edges, nativeColumn);
                var resolvedCrs = ResolvePrimaryCrs(column.Value, nativeColumn, customMetadata);
                srid = resolvedCrs.Srid;
                crs84Implied = resolvedCrs.Crs84Implied;
            }
        }

        if (encoding is null)
        {
            throw new InvalidDataException("GeoParquet primary_column must exactly match an entry in columns.");
        }

        foreach (var native in nativeColumns)
        {
            geometryColumnNames.Add(native.Name);
        }

        return new GeoParquetMetadata
        {
            PrimaryColumn = primaryColumn,
            Encoding = encoding,
            Srid = srid,
            GeometryColumnCount = geometryColumnNames.Count,
            GeometryColumnNames = geometryColumnNames,
            Crs84Implied = crs84Implied,
            IsPlanar = isPlanar,
            CoordinateEpoch = coordinateEpoch,
            EdgeAlgorithm = edgeAlgorithm
        };
    }

    private static string ReadVersion2Encoding(JsonElement column)
    {
        if (!column.TryGetProperty("encoding"u8, out _))
        {
            return "WKB";
        }

        var columnEncoding = RequiredString(column, "encoding");
        if (columnEncoding != "WKB")
        {
            throw new InvalidDataException(
                "GeoParquet 2.0 supports only WKB geometry encoding; GeoArrow native encodings were removed in 2.0.");
        }

        return columnEncoding;
    }

    private static string ReadVersion1Encoding(JsonElement column, string version)
    {
        var columnEncoding = RequiredString(column, "encoding");
        if (columnEncoding is not ("WKB" or "point" or "linestring" or "polygon" or "multipoint" or "multilinestring" or "multipolygon") ||
            (version == "1.0.0" && columnEncoding != "WKB"))
        {
            throw new InvalidDataException("GeoParquet geometry encoding is invalid for the declared version.");
        }

        return columnEncoding;
    }

    private static string? ReadVersion2Edges(JsonElement column)
    {
        if (!column.TryGetProperty("edges"u8, out _))
        {
            return null;
        }

        var edges = RequiredString(column, "edges");
        if (edges is not ("planar" or "spherical" or "vincenty" or "thomas" or "andoyer" or "karney"))
        {
            throw new InvalidDataException(
                "GeoParquet 2.0 'edges' must be 'planar', 'spherical', 'vincenty', 'thomas', 'andoyer', or 'karney'.");
        }

        return edges;
    }

    private static string? ReadVersion1Edges(JsonElement column)
    {
        if (!column.TryGetProperty("edges"u8, out _))
        {
            return null;
        }

        var edges = RequiredString(column, "edges");
        if (edges is not ("planar" or "spherical"))
        {
            throw new InvalidDataException("GeoParquet 'edges' must be 'planar' or 'spherical'.");
        }

        return edges;
    }

    private static double? ReadAndValidateEpoch(JsonElement column)
    {
        if (!column.TryGetProperty("epoch"u8, out var epoch))
        {
            return null;
        }

        if (epoch.ValueKind != JsonValueKind.Number || !epoch.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            throw new InvalidDataException("GeoParquet coordinate epoch must be a finite decimal-year number.");
        }

        return value;
    }

    private static ParquetGeospatialColumn RequireNativeGeospatialColumn(
        string columnName,
        Dictionary<string, ParquetGeospatialColumn> nativeByName)
    {
        if (!nativeByName.TryGetValue(columnName, out var nativeColumn))
        {
            throw new InvalidDataException(
                $"GeoParquet 2.0 geometry column '{columnName}' must use the native Parquet GEOMETRY or GEOGRAPHY logical type.");
        }

        if (nativeColumn.PhysicalType != ParquetGeospatialSchemaReader.ByteArrayPhysicalType)
        {
            throw new InvalidDataException(
                $"GeoParquet 2.0 geometry column '{columnName}' must use BYTE_ARRAY (WKB) physical storage.");
        }

        return nativeColumn;
    }

    private static (bool IsPlanar, string EdgeAlgorithm) ResolvePrimaryEdges(
        string columnName,
        string? metadataEdges,
        ParquetGeospatialColumn? nativeColumn)
    {
        if (nativeColumn?.Kind == ParquetGeospatialKind.Geography)
        {
            if (metadataEdges == "planar")
            {
                throw new InvalidDataException(
                    $"GeoParquet 2.0 column '{columnName}' uses Parquet GEOGRAPHY logical type, which conflicts with planar edges metadata.");
            }

            return (false, nativeColumn.EdgeAlgorithm ?? metadataEdges ?? SphericalEdges);
        }

        var effectiveEdges = metadataEdges ?? "planar";
        return (effectiveEdges == "planar", effectiveEdges);
    }

    private static ResolvedGeoParquetCrs ResolvePrimaryCrs(
        JsonElement column,
        ParquetGeospatialColumn? nativeColumn,
        Dictionary<string, string> customMetadata)
    {
        if (nativeColumn is null)
        {
            var legacySrid = ExtractSrid(column, out var legacyImplied);
            return new ResolvedGeoParquetCrs { Srid = legacySrid, Crs84Implied = legacyImplied };
        }

        var parquetCrs = GeoParquetCrsResolver.ResolveParquetCrs(nativeColumn.Crs, customMetadata);
        if (column.TryGetProperty("crs"u8, out var geoCrs))
        {
            int? geoSrid = geoCrs.ValueKind == JsonValueKind.Null ? null : GeoParquetCrsResolver.Resolve(geoCrs);
            if (geoSrid != parquetCrs.Srid)
            {
                throw new InvalidDataException(
                    "GeoParquet 2.0 column 'crs' metadata conflicts with the Parquet logical type 'crs' property.");
            }
        }

        return parquetCrs;
    }

    private static void ValidateUniqueMetadataProperties(JsonElement element, string[]? knownProperties = null)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if ((knownProperties is null || knownProperties.Contains(property.Name, StringComparer.Ordinal)) &&
                !names.Add(property.Name))
            {
                throw new InvalidDataException("GeoParquet metadata contains duplicate property names.");
            }
        }
    }

    private static string RequiredString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(value.GetString()))
        {
            throw new InvalidDataException($"GeoParquet metadata has unexpected structure: requires a nonempty '{name}' string.");
        }

        return value.GetString()!;
    }

    private static void ValidateGeometryTypes(JsonElement column)
    {
        if (!column.TryGetProperty("geometry_types"u8, out var types) || types.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GeoParquet metadata requires a 'geometry_types' array.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types.EnumerateArray())
        {
            if (type.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("GeoParquet geometry_types entries must be strings.");
            }

            var name = type.GetString()!;
            var baseName = name.EndsWith(" Z", StringComparison.Ordinal) ? name[..^2] : name;
            if (baseName is not ("Point" or "LineString" or "Polygon" or "MultiPoint" or "MultiLineString" or "MultiPolygon" or "GeometryCollection") ||
                !seen.Add(name))
            {
                throw new InvalidDataException("GeoParquet geometry_types entries must be unique supported XY or XYZ geometry types.");
            }
        }
    }

    private static string? GetUnsupportedReason(GeoParquetMetadata metadata) =>
        metadata.Encoding != "WKB" ? UnsupportedEncodingMessage :
        GetUnsupportedEdgesReason(metadata) is { } edgesReason ? edgesReason :
        metadata.GeometryColumnCount > 1 ? UnsupportedMultipleGeometryMessage : null;

    // Spherical edges keep their vertices; any other non-planar interpolation would need the
    // edges densified along its own curve, which the importer does not do.
    private static string? GetUnsupportedEdgesReason(GeoParquetMetadata metadata)
    {
        if (metadata.IsPlanar)
        {
            return null;
        }

        if (!string.Equals(metadata.EdgeAlgorithm, SphericalEdges, StringComparison.Ordinal))
        {
            return $"GeoParquet '{metadata.EdgeAlgorithm}' edges are not supported; this importer accepts planar and spherical edges only.";
        }

        return metadata.Srid is int srid && GeographicSridClassifier.IsGeographicSrid(srid) ? null : SphericalEdgesNeedGeographicCrsMessage;
    }

    private static void ThrowIfUnsupported(GeoParquetMetadata metadata)
    {
        if (GetUnsupportedReason(metadata) is { } reason)
        {
            throw new NotSupportedException(reason);
        }
    }

    private static int? ExtractSrid(JsonElement columnElement, out bool crs84Implied)
    {
        crs84Implied = false;
        // GeoParquet 1.1.0 spec: absent "crs" key defaults to OGC:CRS84 (lon-lat).
        // OGC:CRS84 is mapped to SRID 4326 per industry convention (PostGIS, GDAL, etc.)
        // even though EPSG:4326 officially defines lat-lon axis order. The caller
        // surfaces a warning so operators notice the silent semantics mismatch.
        if (!columnElement.TryGetProperty("crs"u8, out var crs))
        {
            crs84Implied = true;
            return 4326;
        }

        // Explicit JSON null means "no CRS associated with this data".
        if (crs.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return GeoParquetCrsResolver.Resolve(crs);
    }

    private const int MaxPagesPerColumnChunk = 65_536;
    private const int InitialPageHeaderReadBytes = 4096;
    private const int MaxPageHeaderBytes = 1024 * 1024;
    private const int DecompressionProbeBufferSize = 8 * 1024;
    private const int MaxThriftSkipDepth = 32;

    private static async Task ValidateRowGroupMemoryBudgetAsync(
        Stream stream,
        Parquet.Meta.RowGroup? rowGroupMetadata,
        int rowGroupIndex,
        ImportLimits limits,
        CancellationToken cancellationToken)
    {
        if (rowGroupMetadata is null)
        {
            throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} is missing metadata.");
        }

        if (rowGroupMetadata.TotalByteSize < 0)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} declares a negative TotalByteSize ({rowGroupMetadata.TotalByteSize}).");
        }

        if (rowGroupMetadata.NumRows < 0)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} declares a negative NumRows ({rowGroupMetadata.NumRows}).");
        }

        if (rowGroupMetadata.TotalCompressedSize is < 0)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} declares a negative TotalCompressedSize ({rowGroupMetadata.TotalCompressedSize}).");
        }

        var columns = rowGroupMetadata.Columns;
        if (columns is null)
        {
            throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} is missing column chunk metadata.");
        }

        foreach (var chunk in columns)
        {
            ValidateColumnChunkHeaderNonNegative(chunk, rowGroupIndex);
        }

        var maxMemoryBytes = limits.MaxMemoryBytes;
        if (maxMemoryBytes <= 0)
        {
            return;
        }

        if (rowGroupMetadata.TotalByteSize > maxMemoryBytes)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} declares {rowGroupMetadata.TotalByteSize:N0} uncompressed bytes, "
                + $"which exceeds ImportLimits.MaxMemoryBytes ({maxMemoryBytes:N0}). "
                + "Split the file into smaller row groups or increase the configured memory limit.");
        }

        ValidateColumnChunkMetadataBudget(rowGroupMetadata, rowGroupIndex, maxMemoryBytes);
        await ValidateRowGroupPagesBudgetAsync(stream, rowGroupMetadata, rowGroupIndex, maxMemoryBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void ValidateColumnChunkHeaderNonNegative(Parquet.Meta.ColumnChunk chunk, int rowGroupIndex)
    {
        var meta = chunk.MetaData;
        if (meta is null)
        {
            throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} contains a column chunk with missing metadata.");
        }

        if (meta.TotalUncompressedSize < 0
            || meta.TotalCompressedSize < 0
            || meta.NumValues < 0
            || meta.DataPageOffset < 0
            || meta.DictionaryPageOffset is < 0)
        {
            throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} contains negative column chunk metadata sizes or offsets.");
        }
    }

    private static void ValidateColumnChunkMetadataBudget(Parquet.Meta.RowGroup rowGroupMetadata, int rowGroupIndex, long maxMemoryBytes)
    {
        long declaredUncompressedTotal = 0;
        long estimatedDecodedArrayBytes = 0;

        foreach (var chunk in rowGroupMetadata.Columns)
        {
            var meta = chunk.MetaData!;
            if (meta.TotalUncompressedSize > maxMemoryBytes - declaredUncompressedTotal)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "column chunk uncompressed size");
            }

            declaredUncompressedTotal += meta.TotalUncompressedSize;

            var minElementBytes = MinManagedElementBytes(meta.Type);
            var effectiveValues = Math.Max(rowGroupMetadata.NumRows, meta.NumValues);
            if (effectiveValues > (maxMemoryBytes - estimatedDecodedArrayBytes) / minElementBytes)
            {
                throw CreateRowGroupMemoryLimitException(
                    rowGroupIndex,
                    maxMemoryBytes,
                    $"decoded array footprint for {effectiveValues:N0} values");
            }

            estimatedDecodedArrayBytes += effectiveValues * minElementBytes;
        }
    }

    private static async Task ValidateRowGroupPagesBudgetAsync(
        Stream stream,
        Parquet.Meta.RowGroup rowGroupMetadata,
        int rowGroupIndex,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        var originalPosition = stream.Position;
        var probeBuffer = ArrayPool<byte>.Shared.Rent(DecompressionProbeBufferSize);
        try
        {
            long totalPageUncompressedBytes = 0;
            foreach (var chunk in rowGroupMetadata.Columns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalPageUncompressedBytes = await ValidateColumnChunkPagesAsync(
                    stream,
                    chunk.MetaData!,
                    rowGroupMetadata.NumRows,
                    rowGroupIndex,
                    totalPageUncompressedBytes,
                    maxMemoryBytes,
                    probeBuffer,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probeBuffer);
            stream.Position = originalPosition;
        }
    }

    private static async Task<long> ValidateColumnChunkPagesAsync(
        Stream stream,
        Parquet.Meta.ColumnMetaData meta,
        long rowGroupNumRows,
        int rowGroupIndex,
        long totalPageUncompressedBytes,
        long maxMemoryBytes,
        byte[] probeBuffer,
        CancellationToken cancellationToken)
    {
        if (meta.TotalCompressedSize == 0)
        {
            if (meta.NumValues == 0 && rowGroupNumRows == 0)
            {
                return totalPageUncompressedBytes;
            }

            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} contains a zero-byte column chunk for non-empty rows.");
        }

        var startOffset = meta.DictionaryPageOffset is > 0 and var dictOffset
            ? Math.Min(dictOffset, meta.DataPageOffset)
            : meta.DataPageOffset;
        if (startOffset < 4 || meta.TotalCompressedSize > stream.Length - startOffset)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} has column chunk offsets outside file bounds.");
        }

        var chunkEnd = startOffset + meta.TotalCompressedSize;
        var offset = startOffset;
        var pages = 0;
        long scannedDataValues = 0;
        var codec = (int)meta.Codec;

        while (offset < chunkEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++pages > MaxPagesPerColumnChunk)
            {
                throw new InvalidDataException(
                    $"GeoParquet row group {rowGroupIndex} exceeds the maximum page count ({MaxPagesPerColumnChunk}) per column chunk.");
            }

            var page = await ReadPageHeaderAsync(stream, offset, chunkEnd, cancellationToken).ConfigureAwait(false);
            if (page.UncompressedPageSize < 0 || page.CompressedPageSize < 0)
            {
                throw new InvalidDataException(
                    $"GeoParquet row group {rowGroupIndex} contains a page with negative byte length.");
            }

            var payloadStart = offset + page.HeaderByteLength;
            if (page.CompressedPageSize > chunkEnd - payloadStart)
            {
                throw new InvalidDataException(
                    $"GeoParquet row group {rowGroupIndex} contains a page extending past its column chunk.");
            }

            if (page.PageType is 0 or 3)
            {
                if (page.NumValues < 0)
                {
                    throw new InvalidDataException(
                        $"GeoParquet row group {rowGroupIndex} contains a data page with negative value count.");
                }

                scannedDataValues = checked(scannedDataValues + page.NumValues);
                if (scannedDataValues > meta.NumValues)
                {
                    throw new InvalidDataException(
                        $"GeoParquet row group {rowGroupIndex} has a column whose pages declare more values than its column chunk ({meta.NumValues:N0}).");
                }
            }

            var remainingBudget = maxMemoryBytes - totalPageUncompressedBytes;
            if (page.UncompressedPageSize > remainingBudget)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "page uncompressed size");
            }

            var verifiedUncompressedBytes = await VerifyPagePayloadBudgetAsync(
                stream,
                payloadStart,
                page,
                codec,
                remainingBudget,
                probeBuffer,
                rowGroupIndex,
                maxMemoryBytes,
                cancellationToken).ConfigureAwait(false);

            var accountedBytes = Math.Max((long)page.UncompressedPageSize, verifiedUncompressedBytes);
            if (accountedBytes > remainingBudget)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "decompressed page payload");
            }

            if (verifiedUncompressedBytes > page.UncompressedPageSize)
            {
                throw new InvalidDataException(
                    $"GeoParquet row group {rowGroupIndex} decompressed page size ({verifiedUncompressedBytes:N0}) exceeds declared page header size ({page.UncompressedPageSize:N0}).");
            }

            totalPageUncompressedBytes += accountedBytes;
            offset = payloadStart + page.CompressedPageSize;
        }

        if (scannedDataValues < meta.NumValues)
        {
            throw new InvalidDataException(
                $"GeoParquet row group {rowGroupIndex} column chunk compressed byte length does not cover all declared values.");
        }

        return totalPageUncompressedBytes;
    }

    private static async Task<long> VerifyPagePayloadBudgetAsync(
        Stream stream,
        long payloadStart,
        ParsedPageHeader page,
        int codec,
        long remainingBudget,
        byte[] probeBuffer,
        int rowGroupIndex,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        long levelsBytes = 0;
        if (page.PageType == 3)
        {
            if (page.DefinitionLevelsByteLength < 0 || page.RepetitionLevelsByteLength < 0)
            {
                throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} contains negative DataPageV2 level byte lengths.");
            }

            levelsBytes = (long)page.DefinitionLevelsByteLength + page.RepetitionLevelsByteLength;
            if (levelsBytes > page.CompressedPageSize)
            {
                throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} DataPageV2 level lengths exceed page payload.");
            }

            if (levelsBytes > remainingBudget)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "DataPageV2 level payload");
            }
        }

        // Codec 0 = UNCOMPRESSED; DataPageV2 (PageType == 3) can also mark IsCompressed = false.
        if (codec == 0 || (page.PageType == 3 && !page.IsCompressed))
        {
            if (page.CompressedPageSize > remainingBudget)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "uncompressed page payload");
            }

            return page.CompressedPageSize;
        }

        var compressedStart = payloadStart + levelsBytes;
        var compressedLength = page.CompressedPageSize - levelsBytes;
        if (compressedLength == 0)
        {
            return levelsBytes;
        }

        var compressedBudget = remainingBudget - levelsBytes;
        return codec switch
        {
            1 => levelsBytes + await ReadSnappyUncompressedLengthAsync(
                stream, compressedStart, compressedLength, compressedBudget, rowGroupIndex, maxMemoryBytes, cancellationToken).ConfigureAwait(false),
            2 or 4 or 6 => levelsBytes + await MeasureBoundedDecompressedBytesAsync(
                stream, compressedStart, compressedLength, codec, compressedBudget, probeBuffer, rowGroupIndex, maxMemoryBytes, cancellationToken).ConfigureAwait(false),
            (int)Parquet.Meta.CompressionCodec.LZO => throw UnsupportedCompression(codec),
            _ => page.UncompressedPageSize
        };
    }

    private static async Task<long> ReadSnappyUncompressedLengthAsync(
        Stream stream,
        long offset,
        long compressedLength,
        long compressedBudget,
        int rowGroupIndex,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        var headerLen = (int)Math.Min(10, compressedLength);
        var header = new byte[headerLen];
        stream.Position = offset;
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        ulong length = 0;
        var shift = 0;
        for (var i = 0; i < header.Length; i++)
        {
            var b = header[i];
            length |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (length > (ulong)compressedBudget)
                {
                    throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, "Snappy decompressed page payload");
                }

                return (long)length;
            }

            shift += 7;
            if (shift >= 64)
            {
                break;
            }
        }

        throw new InvalidDataException($"GeoParquet row group {rowGroupIndex} contains a malformed Snappy page header.");
    }

    private static async Task<long> MeasureBoundedDecompressedBytesAsync(
        Stream stream,
        long offset,
        long compressedLength,
        int codec,
        long compressedBudget,
        byte[] probeBuffer,
        int rowGroupIndex,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        stream.Position = offset;
        using var slice = new BoundedReadSliceStream(stream, compressedLength);
        await using var decompressor = CreateDecompressor(codec, slice);

        var codecLabel = codec switch
        {
            2 => "GZIP decompressed page payload",
            4 => "Brotli decompressed page payload",
            6 => "Zstd decompressed page payload",
            _ => "decompressed page payload"
        };

        long totalDecompressed = 0;
        while (true)
        {
            var read = await decompressor.ReadAsync(probeBuffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return totalDecompressed;
            }

            if (read > compressedBudget - totalDecompressed)
            {
                throw CreateRowGroupMemoryLimitException(rowGroupIndex, maxMemoryBytes, codecLabel);
            }

            totalDecompressed += read;
        }
    }

    internal static Stream CreateDecompressor(int codec, Stream compressed)
        => codec switch
        {
            2 => new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true),
            4 => new BrotliStream(compressed, CompressionMode.Decompress, leaveOpen: true),
            6 => ZstdCodec.CreateDecompressionStream(compressed),
            _ => throw UnsupportedCompression(codec)
        };

    private static InvalidDataException UnsupportedCompression(int codec)
        => new($"The import does not read this GeoParquet column's {(Parquet.Meta.CompressionCodec)codec} compression with its encoding. Write the file with SNAPPY, GZIP, BROTLI, ZSTD or LZ4_RAW compression.");

    internal static async Task<ParsedPageHeader> ReadPageHeaderAsync(
        Stream stream,
        long offset,
        long chunkEnd,
        CancellationToken cancellationToken)
    {
        var maxAvailable = (int)Math.Min(MaxPageHeaderBytes, chunkEnd - offset);
        if (maxAvailable <= 0)
        {
            throw new InvalidDataException("Parquet page header is truncated.");
        }

        var readSize = Math.Min(InitialPageHeaderReadBytes, maxAvailable);
        while (true)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(readSize);
            try
            {
                stream.Position = offset;
                await stream.ReadExactlyAsync(buffer.AsMemory(0, readSize), cancellationToken).ConfigureAwait(false);
                if (TryParsePageHeader(buffer.AsSpan(0, readSize), out var parsed))
                {
                    return parsed;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (readSize >= maxAvailable)
            {
                throw new InvalidDataException("Parquet page header is malformed or exceeds the supported header size.");
            }

            readSize = Math.Min(readSize * 2, maxAvailable);
        }
    }

    internal static bool TryParsePageHeader(ReadOnlySpan<byte> buffer, out ParsedPageHeader header)
    {
        header = default;
        var reader = new PageHeaderThriftScanner(buffer);
        short lastFieldId = 0;
        var hasType = false;
        var hasUncompressed = false;
        var hasCompressed = false;
        var pageType = 0;
        var uncompressedSize = 0;
        var compressedSize = 0;
        DataPageHeader? version1 = null;
        DataPageHeader? version2 = null;

        while (true)
        {
            if (!reader.TryReadFieldHeader(lastFieldId, out var fieldId, out var fieldType, out var isStop))
            {
                return false;
            }

            if (isStop)
            {
                if (!hasType || !hasUncompressed || !hasCompressed)
                {
                    throw new InvalidDataException("Parquet page header is missing required fields.");
                }

                var dataPage = SelectDataPageHeader(pageType, version1, version2);
                header = new ParsedPageHeader(
                    pageType,
                    uncompressedSize,
                    compressedSize,
                    dataPage.NumValues,
                    dataPage.DefinitionLevelsByteLength,
                    dataPage.RepetitionLevelsByteLength,
                    dataPage.IsCompressed,
                    reader.Position)
                {
                    ValueEncoding = dataPage.ValueEncoding
                };
                return true;
            }

            lastFieldId = fieldId;
            switch (fieldId)
            {
                case 1 when fieldType == 5:
                    if (!reader.TryReadZigZagInt32(out pageType)) return false;
                    hasType = true;
                    break;
                case 2 when fieldType == 5:
                    if (!reader.TryReadZigZagInt32(out uncompressedSize)) return false;
                    hasUncompressed = true;
                    break;
                case 3 when fieldType == 5:
                    if (!reader.TryReadZigZagInt32(out compressedSize)) return false;
                    hasCompressed = true;
                    break;
                case 5 when fieldType == 12:
                    version1 = reader.ReadDataPageHeader(DataPageFields.Version1);
                    if (version1 is null) return false;
                    break;
                case 8 when fieldType == 12:
                    version2 = reader.ReadDataPageHeader(DataPageFields.Version2);
                    if (version2 is null) return false;
                    break;
                case 1 or 2 or 3 or 5 or 8:
                    throw new InvalidDataException("Parquet page header field has an unexpected type.");
                default:
                    if (!reader.TrySkipValue(fieldType, 0)) return false;
                    break;
            }
        }
    }

    // A page may carry the header of either version; only the one for its type describes its values.
    private static DataPageHeader SelectDataPageHeader(int pageType, DataPageHeader? version1, DataPageHeader? version2)
        => pageType switch
        {
            0 => version1,
            3 => version2,
            _ => new DataPageHeader()
        } ?? throw new InvalidDataException($"Parquet data page has no header for its page type ({pageType}).");

    private static int MinManagedElementBytes(Parquet.Meta.Type physicalType) => physicalType switch
    {
        Parquet.Meta.Type.BOOLEAN => 1,
        Parquet.Meta.Type.INT32 or Parquet.Meta.Type.FLOAT => 4,
        _ => 8
    };

    private static InvalidDataException CreateRowGroupMemoryLimitException(int rowGroupIndex, long maxMemoryBytes, string source)
        => new(
            $"GeoParquet row group {rowGroupIndex} {source} exceeds ImportLimits.MaxMemoryBytes ({maxMemoryBytes:N0}). "
            + "Split the file into smaller row groups or increase the configured memory limit.");

    internal readonly record struct ParsedPageHeader(
        int PageType,
        int UncompressedPageSize,
        int CompressedPageSize,
        int NumValues,
        int DefinitionLevelsByteLength,
        int RepetitionLevelsByteLength,
        bool IsCompressed,
        int HeaderByteLength)
    {
        public int ValueEncoding { get; init; }
    }

    private sealed record DataPageHeader
    {
        public int NumValues { get; set; }

        public int ValueEncoding { get; set; }

        public int DefinitionLevelsByteLength { get; set; }

        public int RepetitionLevelsByteLength { get; set; }

        public bool IsCompressed { get; set; } = true;
    }

    // The ids of the fields each data page version stores; zero for a field the version does not have.
    private sealed record DataPageFields(short NumValues, short ValueEncoding)
    {
        public static readonly DataPageFields Version1 = new(NumValues: 1, ValueEncoding: 2);

        public static readonly DataPageFields Version2 = new(NumValues: 1, ValueEncoding: 4)
        {
            DefinitionLevelsByteLength = 5,
            RepetitionLevelsByteLength = 6,
            IsCompressed = 7
        };

        public short DefinitionLevelsByteLength { get; private init; }

        public short RepetitionLevelsByteLength { get; private init; }

        public short IsCompressed { get; private init; }

        public bool Contains(short fieldId)
            => fieldId == NumValues || fieldId == ValueEncoding || fieldId == DefinitionLevelsByteLength
                || fieldId == RepetitionLevelsByteLength || fieldId == IsCompressed;
    }

    private ref struct PageHeaderThriftScanner(ReadOnlySpan<byte> buffer)
    {
        private const byte TrueType = 1;
        private const byte FalseType = 2;
        private const byte Int32Type = 5;

        private readonly ReadOnlySpan<byte> _buffer = buffer;

        public int Position { get; private set; }

        // Null when the buffer ends before the header does.
        public DataPageHeader? ReadDataPageHeader(DataPageFields fields)
        {
            var header = new DataPageHeader();
            short lastFieldId = 0;
            while (TryReadFieldHeader(lastFieldId, out var fieldId, out var fieldType, out var isStop))
            {
                if (isStop)
                {
                    return header;
                }

                lastFieldId = fieldId;
                if (fieldId == fields.IsCompressed && fieldType is TrueType or FalseType)
                {
                    header.IsCompressed = fieldType == TrueType;
                }
                else if (fieldType != Int32Type && fields.Contains(fieldId))
                {
                    throw new InvalidDataException("Parquet data page header field has an unexpected type.");
                }
                else if (fieldType != Int32Type)
                {
                    if (!TrySkipValue(fieldType, 1)) return null;
                }
                else if (!TryReadZigZagInt32(out var value))
                {
                    return null;
                }
                else
                {
                    Store(header, fields, (fieldId, value));
                }
            }

            return null;
        }

        private static void Store(DataPageHeader header, DataPageFields fields, (short Id, int Value) field)
        {
            if (field.Id == fields.NumValues) header.NumValues = field.Value;
            else if (field.Id == fields.ValueEncoding) header.ValueEncoding = field.Value;
            else if (field.Id == fields.DefinitionLevelsByteLength) header.DefinitionLevelsByteLength = field.Value;
            else if (field.Id == fields.RepetitionLevelsByteLength) header.RepetitionLevelsByteLength = field.Value;
        }

        public bool TryReadFieldHeader(short lastFieldId, out short fieldId, out byte fieldType, out bool isStop)
        {
            fieldId = 0;
            fieldType = 0;
            isStop = false;
            if (!TryReadByte(out var header))
            {
                return false;
            }

            if (header == 0)
            {
                isStop = true;
                return true;
            }

            fieldType = (byte)(header & 0x0F);
            var delta = (header >> 4) & 0x0F;
            if (delta != 0)
            {
                fieldId = (short)(lastFieldId + delta);
                return true;
            }

            if (!TryReadZigZagInt32(out var rawId))
            {
                return false;
            }

            if (rawId is < short.MinValue or > short.MaxValue)
            {
                throw new InvalidDataException("Parquet page header field identifier is out of range.");
            }

            fieldId = (short)rawId;
            return true;
        }

        public bool TryReadZigZagInt32(out int value)
        {
            value = 0;
            if (!TryReadVarUInt32(out var encoded))
            {
                return false;
            }

            value = (int)((encoded >> 1) ^ (uint)-(int)(encoded & 1));
            return true;
        }

        public bool TrySkipValue(byte fieldType, int depth)
        {
            if (depth > MaxThriftSkipDepth)
            {
                throw new InvalidDataException("Parquet page header exceeds maximum Thrift nesting depth.");
            }

            switch (fieldType)
            {
                case 1 or 2:
                    return true;
                case 3:
                    return TrySkipBytes(1);
                case 4 or 5:
                    return ReadVarUInt(32).HasValue;
                case 6:
                    return ReadVarUInt(64).HasValue;
                case 7:
                    return TrySkipBytes(8);
                case 8:
                    return TryReadVarUInt32(out var len) && len <= int.MaxValue && TrySkipBytes((int)len);
                case 9 or 10:
                    return TrySkipCollection(depth + 1);
                case 11:
                    return TrySkipMap(depth + 1);
                case 12:
                    return TrySkipStruct(depth + 1);
                case 13:
                    return TrySkipBytes(16);
                default:
                    throw new InvalidDataException($"Unsupported Parquet page header Thrift type '{fieldType}'.");
            }
        }

        private bool TrySkipCollection(int depth)
        {
            if (!TryReadByte(out var header))
            {
                return false;
            }

            var elemType = (byte)(header & 0x0F);
            var size = (header >> 4) & 0x0F;
            int count;
            if (size == 15)
            {
                if (!TryReadVarUInt32(out var rawCount) || rawCount > int.MaxValue)
                {
                    return false;
                }

                count = (int)rawCount;
            }
            else
            {
                count = size;
            }

            for (var i = 0; i < count; i++)
            {
                if (elemType is 1 or 2)
                {
                    if (!TrySkipBytes(1)) return false;
                }
                else if (!TrySkipValue(elemType, depth))
                {
                    return false;
                }
            }

            return true;
        }

        private bool TrySkipMap(int depth)
        {
            if (!TryReadVarUInt32(out var rawCount) || rawCount > int.MaxValue)
            {
                return false;
            }

            if (rawCount == 0)
            {
                return true;
            }

            if (!TryReadByte(out var kvTypes))
            {
                return false;
            }

            var keyType = (byte)((kvTypes >> 4) & 0x0F);
            var valType = (byte)(kvTypes & 0x0F);
            for (var i = 0; i < (int)rawCount; i++)
            {
                if (!(keyType is 1 or 2 ? TrySkipBytes(1) : TrySkipValue(keyType, depth))) return false;
                if (!(valType is 1 or 2 ? TrySkipBytes(1) : TrySkipValue(valType, depth))) return false;
            }

            return true;
        }

        private bool TrySkipStruct(int depth)
        {
            short lastFieldId = 0;
            while (true)
            {
                if (!TryReadFieldHeader(lastFieldId, out var fieldId, out var fieldType, out var isStop))
                {
                    return false;
                }

                if (isStop)
                {
                    return true;
                }

                lastFieldId = fieldId;
                if (!TrySkipValue(fieldType, depth))
                {
                    return false;
                }
            }
        }

        private bool TryReadByte(out byte value)
        {
            if (Position >= _buffer.Length)
            {
                value = 0;
                return false;
            }

            value = _buffer[Position++];
            return true;
        }

        private bool TrySkipBytes(int count)
        {
            if (count < 0 || count > _buffer.Length - Position)
            {
                return false;
            }

            Position += count;
            return true;
        }

        private bool TryReadVarUInt32(out uint value)
        {
            var raw = ReadVarUInt(32);
            value = (uint)(raw ?? 0);
            return raw.HasValue;
        }

        private ulong? ReadVarUInt(int bits)
        {
            ulong value = 0;
            var lastShift = bits == 32 ? 28 : 63;
            var maxLast = (1UL << (bits - lastShift)) - 1;
            for (var shift = 0; shift <= lastShift; shift += 7)
            {
                if (!TryReadByte(out var current))
                {
                    return null;
                }

                if (shift == lastShift && current > maxLast)
                {
                    throw new InvalidDataException($"Malformed Parquet page header varint{bits}.");
                }

                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new InvalidDataException($"Malformed Parquet page header varint{bits}.");
        }
    }

    internal sealed class BoundedReadSliceStream(Stream inner, long remainingBytes) : Stream
    {
        private long _remaining = remainingBytes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            // No-op: read-only slice stream.
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var read = inner.Read(buffer[..toRead]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, _remaining);
            var read = await inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record GeoParquetMetadata
    {
        public required string PrimaryColumn { get; init; }
        public required string Encoding { get; init; }
        public int? Srid { get; init; }
        public int GeometryColumnCount { get; init; }
        public required HashSet<string> GeometryColumnNames { get; init; }
        public bool Crs84Implied { get; init; }
        public bool IsPlanar { get; init; }
        public double? CoordinateEpoch { get; init; }
        public string? EdgeAlgorithm { get; init; }
    }
}
