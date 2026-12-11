// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using Honua.Core.Features.FeatureStore.Services;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using Parquet;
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
        var recordCount = 0;
        for (var rg = 0; rg < reader.RowGroupCount; rg++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rowGroupMetadata = reader.Metadata?.RowGroups[rg];
            if (limits.MaxMemoryBytes > 0 && rowGroupMetadata?.TotalByteSize > limits.MaxMemoryBytes)
            {
                throw new InvalidDataException(
                    $"GeoParquet row group {rg} declares {rowGroupMetadata.TotalByteSize:N0} uncompressed bytes, "
                    + $"which exceeds ImportLimits.MaxMemoryBytes ({limits.MaxMemoryBytes:N0}). "
                    + "Split the file into smaller row groups or increase the configured memory limit.");
            }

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
                    if (value is DateTimeOffset dto)
                    {
                        attributes.Add(name, dto);
                    }
                    else if (value is DateTime dt)
                    {
                        attributes.Add(name, new DateTimeOffset(dt, TimeSpan.Zero));
                    }
                    else
                    {
                        attributes.Add(name, value);
                    }
                }

                foreach (var (name, values) in nestedAttributes)
                {
                    if (values.Count != geometryData.Length)
                    {
                        throw new InvalidDataException("GeoParquet nested attribute row count does not match the geometry column.");
                    }
                    attributes.Add(name, values[row]);
                }

                NetTopologySuite.Geometries.Geometry? geometry = null;
                var wkbBytes = geometryData[row];
                var declaredZ = false;
                if (wkbBytes != null)
                {
                    if (!WkbSridNormalizer.TryGetDeclaredOrdinates(wkbBytes, out declaredZ, out var hasM) || hasM)
                    {
                        throw new InvalidDataException("GeoParquet WKB must contain supported XY or XYZ geometry types; measured, nonlinear, or malformed WKB is not accepted.");
                    }
                    try
                    {
                        geometry = wkbReader.Read(wkbBytes);
                    }
                    catch (Exception ex) when (ex is ParseException or FormatException)
                    {
                        throw new InvalidDataException(
                            $"Row {row} in row group {rg} contains invalid WKB geometry data.", ex);
                    }
                }

                yield return new GeoParquetSourceFeature(geometry, attributes, declaredZ, geoMeta.IsPlanar);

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
        IAttributesTable attributes,
        bool declaredZ,
        bool planarEdges) : IFeature, IImportGeometrySource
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
        public bool HasDeclaredZ => declaredZ;
        public bool HasDeclaredM => false;
        public bool HasPlanarEdges => planarEdges;
    }

    internal sealed record GeoParquetFileMetadata(
        int? Srid,
        bool IsWkbEncoding,
        string[] Warnings,
        long TotalRowCount,
        string? UnsupportedReason,
        double? CoordinateEpoch = null,
        bool Crs84Implied = false);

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

        return metadata.Srid is int srid && DistanceConversions.IsGeographicSrid(srid) ? null : SphericalEdgesNeedGeographicCrsMessage;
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
