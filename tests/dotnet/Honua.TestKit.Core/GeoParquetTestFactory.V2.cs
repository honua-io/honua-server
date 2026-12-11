// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Parquet;
using Parquet.Schema;
using ParquetDataColumn = Parquet.Data.DataColumn;

namespace Honua.TestKit;

public static partial class GeoParquetTestFactory
{
    public sealed record GeoParquet2Options
    {
        public bool IsGeography { get; init; }
        public string? ParquetCrs { get; init; }
        public int? GeographyAlgorithm { get; init; }
        public bool IncludeGeoMetadata { get; init; } = true;
        public string GeoVersion { get; init; } = "2.0.0";
        public string? GeoEncoding { get; init; } = "WKB";
        public string? GeoEdges { get; init; }
        public object? GeoCrs { get; init; }
        public bool IncludeGeoCrsProperty { get; init; }
        public bool PatchNativeLogicalType { get; init; } = true;
        public Dictionary<string, string>? ExtraFileMetadata { get; init; }
        public double X { get; init; } = -122.4194;
        public double Y { get; init; } = 37.7749;
        public bool IncludeSecondaryNativeColumn { get; init; }
        public string? GeometryParentStruct { get; init; }
    }

    public static async Task<MemoryStream> CreateGeoParquet2StreamAsync(GeoParquet2Options? options = null)
    {
        options ??= new GeoParquet2Options();
        var bytes = await WriteBaseGeoParquet2Async(options);
        if (options.PatchNativeLogicalType)
        {
            bytes = InjectNativeGeospatialLogicalType(bytes, "geometry", options);
            if (options.IncludeSecondaryNativeColumn)
            {
                bytes = InjectNativeGeospatialLogicalType(bytes, "geometry2", options);
            }
        }

        return new MemoryStream(bytes);
    }

    private static async Task<byte[]> WriteBaseGeoParquet2Async(GeoParquet2Options options)
    {
        var objectIdField = new DataField<long?>("objectid");
        var nameField = new DataField<string>("name", true);
        var geometryField = new DataField<byte[]>("geometry", true);
        var secondaryField = new DataField<byte[]>("geometry2", true);
        Field geometrySchemaField = options.GeometryParentStruct is { } parent ? new StructField(parent, geometryField) : geometryField;
        var schema = options.IncludeSecondaryNativeColumn
            ? new ParquetSchema(objectIdField, nameField, geometrySchemaField, secondaryField)
            : new ParquetSchema(objectIdField, nameField, geometrySchemaField);
        var metadata = BuildGeoParquet2Metadata(options);
        var geometryBytes = new WKBWriter().Write(new Point(options.X, options.Y));

        using var raw = new MemoryStream();
        using (var writer = await ParquetWriter.CreateAsync(schema, raw))
        {
            if (metadata.Count > 0)
            {
                writer.CustomMetadata = metadata;
            }

            using var rowGroupWriter = writer.CreateRowGroup();
            await rowGroupWriter.WriteColumnAsync(new ParquetDataColumn(objectIdField, SingleObjectId));
            await rowGroupWriter.WriteColumnAsync(new ParquetDataColumn(nameField, SingleName));
            await rowGroupWriter.WriteColumnAsync(new ParquetDataColumn(geometryField, new[] { geometryBytes }));
            if (options.IncludeSecondaryNativeColumn)
            {
                await rowGroupWriter.WriteColumnAsync(new ParquetDataColumn(secondaryField, new[] { geometryBytes }));
            }
        }

        return raw.ToArray();
    }

    private static Dictionary<string, string> BuildGeoParquet2Metadata(GeoParquet2Options options)
    {
        var metadata = options.ExtraFileMetadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(options.ExtraFileMetadata, StringComparer.Ordinal);
        if (!options.IncludeGeoMetadata)
        {
            return metadata;
        }

        metadata["geo"] = JsonSerializer.Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = options.GeoVersion,
            ["primary_column"] = "geometry",
            ["columns"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["geometry"] = BuildGeoColumnMetadata(options)
            }
        });
        return metadata;
    }

    private static Dictionary<string, object?> BuildGeoColumnMetadata(GeoParquet2Options options)
    {
        var geomColumn = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["geometry_types"] = PointGeometryTypes
        };
        if (options.GeoEncoding is not null)
        {
            geomColumn["encoding"] = options.GeoEncoding;
        }
        if (options.GeoEdges is not null)
        {
            geomColumn["edges"] = options.GeoEdges;
        }
        if (options.IncludeGeoCrsProperty)
        {
            geomColumn["crs"] = options.GeoCrs;
        }

        return geomColumn;
    }
}
