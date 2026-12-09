// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Apache.Arrow;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Geometries;

namespace Honua.Infrastructure.Services;

// GeoParquet 2.0 stores geometry in a native Parquet GEOMETRY column. The encoder writes plain
// BYTE_ARRAY WKB, so the footer is edited afterwards: the column gains the GEOMETRY logical type
// carrying the same CRS as the `geo` metadata, every row group gains geospatial statistics, and the
// byte-wise min/max statistics, which mean nothing for WKB, are dropped. Arrow readers restore the
// Arrow schema embedded in the footer ahead of the Parquet logical type, so the Arrow field declares
// geoarrow.wkb with that CRS too; otherwise PyArrow reads the column as plain binary.
public static partial class GeoParquetFeatureWriter
{
    private const short FileSchema = 2;
    private const short SchemaElementName = 4;
    private const short SchemaElementNumChildren = 5;
    private const short SchemaElementLogicalType = 10;
    private const short LogicalTypeGeometry = 17;
    private const short GeometryTypeCrs = 1;
    private const short ColumnStatistics = 12;
    private static readonly short[] ByteOrderStatisticsFields = [1, 2, 5, 6, 7, 8];
    private const short ColumnGeospatialStatistics = 17;
    private const short RowGroupNumRows = 3;
    private const string ArrowExtensionNameKey = "ARROW:extension:name";
    private const string ArrowExtensionMetadataKey = "ARROW:extension:metadata";
    private const string GeoArrowWkbExtensionName = "geoarrow.wkb";
    private const string Crs84GeoArrowMetadata = @"{""crs"":""OGC:CRS84"",""crs_type"":""authority_code""}";

    private sealed record NativeGeometryColumn(string Name, string? Crs);

    private static void WriteNativeGeometryColumn(Stream parquet, Schema schema, NativeGeometryStatistics? statistics)
    {
        if (NativeGeometryColumnOf(schema) is not { } column)
        {
            return;
        }

        var (metadata, footerStart) = ParquetFooter.Read(parquet);
        SetGeometryLogicalType(metadata, column);
        var rowGroups = ParquetFooter.RowGroups(metadata);
        var rowGroupStatistics = statistics?.ForRowGroups(rowGroups.Select(group => group.IntegerField(RowGroupNumRows) ?? 0).ToList());
        for (var rowGroup = 0; rowGroup < rowGroups.Count; rowGroup++)
        {
            var chunk = ParquetFooter.ColumnMetadata(rowGroups[rowGroup], column.Name);
            RemoveByteOrderStatistics(chunk);
            if (rowGroupStatistics?[rowGroup].ToThrift() is { } geospatial)
            {
                chunk.SetStruct(ColumnGeospatialStatistics, geospatial);
            }
        }

        ParquetFooter.Replace(parquet, footerStart, metadata);
    }

    private static Schema WithGeoArrowGeometryField(Schema schema)
    {
        if (NativeGeometryColumnOf(schema) is not { } column)
        {
            return schema;
        }

        var extensionMetadata = column.Crs is { } crs ? $@"{{""crs"":{crs},""crs_type"":""projjson""}}" : Crs84GeoArrowMetadata;
        var fields = schema.FieldsList
            .Select(field => field.Name == column.Name
                ? new Field(field.Name, field.DataType, field.IsNullable,
                [
                    new(ArrowExtensionNameKey, GeoArrowWkbExtensionName),
                    new(ArrowExtensionMetadataKey, extensionMetadata),
                ])
                : field)
            .ToList();
        return new Schema(fields, schema.Metadata);
    }

    private static NativeGeometryColumn? NativeGeometryColumnOf(Schema schema)
    {
        if (schema.Metadata is null || !schema.Metadata.TryGetValue(GeoMetadataKey, out var geo))
        {
            return null;
        }

        using var document = JsonDocument.Parse(geo);
        var root = document.RootElement;
        if (root.GetProperty("version").GetString() != NativeGeometryMetadataVersion)
        {
            return null;
        }

        var name = root.GetProperty("primary_column").GetString()!;
        var crs = root.GetProperty("columns").GetProperty(name).TryGetProperty("crs", out var declared)
            ? declared.GetRawText()
            : null;
        return new NativeGeometryColumn(name, crs);
    }

    // Min/max over WKB bytes mean nothing; the null count stays.
    private static void RemoveByteOrderStatistics(ThriftCompactStruct chunk)
    {
        if (!chunk.Has(ColumnStatistics))
        {
            return;
        }

        var statistics = chunk.StructField(ColumnStatistics);
        foreach (var field in ByteOrderStatisticsFields)
        {
            statistics.Remove(field);
        }
    }

    // An omitted Parquet crs means OGC:CRS84, exactly as an omitted `geo` crs does.
    private static void SetGeometryLogicalType(ThriftCompactStruct metadata, NativeGeometryColumn column)
    {
        var element = TopLevelLeaf(metadata.ListField(FileSchema), column.Name);
        var geometry = new ThriftCompactStruct();
        if (column.Crs is { } crs)
        {
            geometry.SetString(GeometryTypeCrs, crs);
        }

        var logicalType = new ThriftCompactStruct();
        logicalType.SetStruct(LogicalTypeGeometry, geometry);
        element.SetStruct(SchemaElementLogicalType, logicalType);
    }

    // The schema is a depth-first list under a root element; skip each top-level field's subtree.
    private static ThriftCompactStruct TopLevelLeaf(IReadOnlyList<object> elements, string name)
    {
        var index = 1;
        while (index < elements.Count)
        {
            var element = (ThriftCompactStruct)elements[index];
            if (element.StringField(SchemaElementName) == name && !element.Has(SchemaElementNumChildren))
            {
                return element;
            }

            for (var pending = 1; pending > 0; index++)
            {
                pending += (int)(((ThriftCompactStruct)elements[index]).IntegerField(SchemaElementNumChildren) ?? 0) - 1;
            }
        }

        throw new InvalidDataException($"Parquet schema has no top-level column '{name}'.");
    }

    // Gathers geospatial statistics while batches are encoded, so the written file is never read back.
    // Segments end wherever the encoder can start a row group: buffered artifact writes every
    // RowsPerRowGroup rows of the file, response writes at each batch and every MaxRowsPerBatch rows
    // within it, so there is at most one segment per row group. They are merged per row group from the
    // footer's row counts; a segment crossing a row group is a writer defect and fails.
    private sealed class NativeGeometryStatistics
    {
        private readonly string _column;
        private readonly int? _rowsPerRowGroup;
        private readonly int _rowsPerChunk;
        private readonly List<StatisticsSegment> _segments = [];
        private long _fileRows;

        private NativeGeometryStatistics(string column, GeoParquetLimits limits)
        {
            _column = column;
            _rowsPerRowGroup = limits.RowsPerRowGroup;
            _rowsPerChunk = limits.MaxRowsPerBatch;
        }

        public static NativeGeometryStatistics? For(Schema schema, GeoParquetLimits limits)
            => NativeGeometryColumnOf(schema) is { } column ? new NativeGeometryStatistics(column.Name, limits) : null;

        public void Add(RecordBatch batch)
        {
            var geometry = (BinaryArray)batch.Column(batch.Schema.GetFieldIndex(_column));
            var batchStart = _fileRows;
            for (var row = 0; row < geometry.Length; row++, _fileRows++)
            {
                if (StartsRowGroup(_fileRows - batchStart))
                {
                    _segments.Add(new StatisticsSegment());
                }

                _segments[^1].Add(geometry.IsNull(row) ? null : geometry.GetBytes(row).ToArray());
            }
        }

        public GeospatialStatistics[] ForRowGroups(IReadOnlyList<long> rowGroupRows)
        {
            var pending = new Queue<StatisticsSegment>(_segments);
            var merged = rowGroupRows.Select(rows => MergeRowGroup(pending, rows)).ToArray();
            return pending.Count == 0
                ? merged
                : throw new InvalidOperationException("GeoParquet geometry statistics cover more rows than were written.");
        }

        private static GeospatialStatistics MergeRowGroup(Queue<StatisticsSegment> pending, long rowGroupRows)
        {
            var statistics = new GeospatialStatistics();
            for (long rows = 0; rows < rowGroupRows;)
            {
                if (!pending.TryDequeue(out var segment) || (rows += segment.Rows) > rowGroupRows)
                {
                    throw new InvalidOperationException("GeoParquet geometry statistics do not align with the written row groups.");
                }

                statistics.Merge(segment.Statistics);
            }

            return statistics;
        }

        private bool StartsRowGroup(long batchRow)
            => _rowsPerRowGroup is int rowsPerRowGroup
                ? _fileRows % rowsPerRowGroup == 0
                : batchRow % _rowsPerChunk == 0;

        private sealed class StatisticsSegment
        {
            public long Rows { get; private set; }

            public GeospatialStatistics Statistics { get; } = new();

            public void Add(byte[]? wkb)
            {
                Statistics.Add(wkb);
                Rows++;
            }
        }
    }

    // Parquet GeospatialStatistics: a bounding box over every coordinate and the ISO WKB type codes
    // present, so a reader can skip row groups without decoding geometry.
    private sealed class GeospatialStatistics : ICoordinateSequenceFilter
    {
        private const short BoundingBoxField = 1;
        private const short GeometryTypesField = 2;
        private const short XMinField = 1;
        private const short XMaxField = 2;
        private const short YMinField = 3;
        private const short YMaxField = 4;
        private const short ZMinField = 5;
        private const short ZMaxField = 6;
        private const int IsoZTypeOffset = 1000;

        private readonly SortedSet<int> _geometryTypes = [];
        private double _xMin = double.PositiveInfinity;
        private double _xMax = double.NegativeInfinity;
        private double _yMin = double.PositiveInfinity;
        private double _yMax = double.NegativeInfinity;
        private double _zMin = double.PositiveInfinity;
        private double _zMax = double.NegativeInfinity;

        public bool Done => false;

        public bool GeometryChanged => false;

        public void Add(byte[]? wkb)
        {
            if (wkb is null)
            {
                return;
            }

            if (!WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out _))
            {
                throw new InvalidDataException("GeoParquet geometry column holds invalid WKB.");
            }

            var geometry = DimensionPreservingWkbReader.Read(wkb);
            _geometryTypes.Add((int)geometry.OgcGeometryType + (hasZ ? IsoZTypeOffset : 0));
            geometry.Apply(this);
        }

        public void Merge(GeospatialStatistics other)
        {
            _geometryTypes.UnionWith(other._geometryTypes);
            (_xMin, _xMax) = (Math.Min(_xMin, other._xMin), Math.Max(_xMax, other._xMax));
            (_yMin, _yMax) = (Math.Min(_yMin, other._yMin), Math.Max(_yMax, other._yMax));
            (_zMin, _zMax) = (Math.Min(_zMin, other._zMin), Math.Max(_zMax, other._zMax));
        }

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = seq.GetX(i);
            var y = seq.GetY(i);
            if (double.IsFinite(x) && double.IsFinite(y))
            {
                (_xMin, _xMax) = (Math.Min(_xMin, x), Math.Max(_xMax, x));
                (_yMin, _yMax) = (Math.Min(_yMin, y), Math.Max(_yMax, y));
            }

            if (seq.HasZ && seq.GetZ(i) is var z && double.IsFinite(z))
            {
                (_zMin, _zMax) = (Math.Min(_zMin, z), Math.Max(_zMax, z));
            }
        }

        public ThriftCompactStruct? ToThrift()
        {
            if (_geometryTypes.Count == 0)
            {
                return null;
            }

            var statistics = new ThriftCompactStruct();
            if (_xMin <= _xMax)
            {
                statistics.SetStruct(BoundingBoxField, BoundingBox());
            }

            statistics.SetI32List(GeometryTypesField, _geometryTypes);
            return statistics;
        }

        private ThriftCompactStruct BoundingBox()
        {
            var box = new ThriftCompactStruct();
            box.SetDouble(XMinField, _xMin);
            box.SetDouble(XMaxField, _xMax);
            box.SetDouble(YMinField, _yMin);
            box.SetDouble(YMaxField, _yMax);
            if (_zMin <= _zMax)
            {
                box.SetDouble(ZMinField, _zMin);
                box.SetDouble(ZMaxField, _zMax);
            }

            return box;
        }
    }
}
