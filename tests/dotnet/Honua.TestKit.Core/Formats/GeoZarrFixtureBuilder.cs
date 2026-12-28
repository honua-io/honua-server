// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.TestKit.Formats;

public sealed class CountingZarrRangeReader : ICloudRangeReader
{
    private readonly InMemoryZarrRangeReader _inner;
    private readonly List<string> _keysRead = [];

    public CountingZarrRangeReader(Dictionary<string, byte[]> objects)
    {
        _inner = new InMemoryZarrRangeReader(objects);
    }

    public CloudStorageProvider Provider => _inner.Provider;

    public IReadOnlyList<string> KeysRead
    {
        get
        {
            lock (_keysRead)
            {
                return [.. _keysRead];
            }
        }
    }

    public void ResetCounts()
    {
        lock (_keysRead)
        {
            _keysRead.Clear();
        }
    }

    Task<byte[]> ICloudRangeReader.ReadRangeAsync(
        string bucket,
        string key,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        lock (_keysRead)
        {
            _keysRead.Add(key);
        }

        return _inner.ReadRangeAsync(bucket, key, offset, length, cancellationToken);
    }

    Task<Stream> ICloudRangeReader.ReadRangeStreamAsync(
        string bucket,
        string key,
        long offset,
        int length,
        CancellationToken cancellationToken)
    {
        lock (_keysRead)
        {
            _keysRead.Add(key);
        }

        return _inner.ReadRangeStreamAsync(bucket, key, offset, length, cancellationToken);
    }

    public Task<long> GetObjectSizeAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
        => _inner.GetObjectSizeAsync(bucket, key, cancellationToken);

    public Task<CloudObjectMetadata> GetObjectMetadataAsync(
        string bucket,
        string key,
        CancellationToken cancellationToken = default)
        => _inner.GetObjectMetadataAsync(bucket, key, cancellationToken);
}

public readonly record struct GeoZarrFixtureSpec
{
    public required string Root { get; init; }

    public int BaseRows { get; init; }

    public int BaseCols { get; init; }

    public int ChunkSize { get; init; }

    public int Srid { get; init; }

    public double XMin { get; init; }

    public double YMin { get; init; }

    public double XMax { get; init; }

    public double YMax { get; init; }

    public int LevelCount { get; init; }
}

public static class GeoZarrFixtureBuilder
{
    private const string ProjUuid = "f17cb550-5864-4468-aeb7-f3180cfb622f";
    private const string SpatialUuid = "689b58e2-cf7b-45e0-9fff-9cfc0883d6b4";
    private const string MultiscalesUuid = "d35379db-88df-4056-af3a-620245f8e347";
    private static readonly double[] ScaleByTwo = [2.0, 2.0];
    private static readonly double[] ZeroTranslation = [0.0, 0.0];
    private static readonly string[] SpatialDimsYx = ["y", "x"];

    public static Dictionary<string, byte[]> BuildV3MultiscalePyramid(GeoZarrFixtureSpec spec)
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var levels = spec.LevelCount > 0 ? spec.LevelCount : 3;
        var layout = new List<object>(levels);

        for (var level = 0; level < levels; level++)
        {
            var factor = 1 << level;
            var rows = Math.Max(1, spec.BaseRows / factor);
            var cols = Math.Max(1, spec.BaseCols / factor);
            var chunkRows = Math.Min(spec.ChunkSize, rows);
            var chunkCols = Math.Min(spec.ChunkSize, cols);
            var asset = level.ToString(CultureInfo.InvariantCulture);

            layout.Add(BuildV3LayoutEntry(level, asset));
            WriteV3LevelArray(objects, spec, (level, asset, rows, cols, chunkRows, chunkCols));
        }

        objects[spec.Root + "/zarr.json"] = JsonSerializer.SerializeToUtf8Bytes(BuildV3RootDocument(spec, layout));
        return objects;
    }

    private static Dictionary<string, object> BuildV3LayoutEntry(int level, string asset)
        => level == 0
            ? new Dictionary<string, object> { ["asset"] = asset }
            : new Dictionary<string, object>
            {
                ["asset"] = asset,
                ["derived_from"] = (level - 1).ToString(CultureInfo.InvariantCulture),
                ["resampling_method"] = "average",
                ["transform"] = new Dictionary<string, object>
                {
                    ["scale"] = ScaleByTwo,
                    ["translation"] = ZeroTranslation,
                },
            };

    private static Dictionary<string, object> BuildV3RootDocument(GeoZarrFixtureSpec spec, List<object> layout)
    {
        var baseResX = (spec.XMax - spec.XMin) / spec.BaseCols;
        var baseResY = (spec.YMax - spec.YMin) / spec.BaseRows;
        return new Dictionary<string, object>
        {
            ["zarr_format"] = 3,
            ["node_type"] = "group",
            ["attributes"] = new Dictionary<string, object>
            {
                ["zarr_conventions"] = BuildConventionsList(),
                ["proj:code"] = $"EPSG:{spec.Srid.ToString(CultureInfo.InvariantCulture)}",
                ["spatial:dimensions"] = SpatialDimsYx,
                ["spatial:transform"] = new[] { baseResX, 0.0, spec.XMin, 0.0, -baseResY, spec.YMax },
                ["spatial:bbox"] = new[] { spec.XMin, spec.YMin, spec.XMax, spec.YMax },
                ["spatial:shape"] = new[] { spec.BaseRows, spec.BaseCols },
                ["spatial:registration"] = "pixel",
                ["multiscales"] = new Dictionary<string, object>
                {
                    ["resampling_method"] = "average",
                    ["layout"] = layout,
                },
            },
        };
    }

    private static object[] BuildConventionsList()
        =>
        [
            new Dictionary<string, object> { ["uuid"] = ProjUuid, ["name"] = "proj" },
            new Dictionary<string, object> { ["uuid"] = SpatialUuid, ["name"] = "spatial" },
            new Dictionary<string, object> { ["uuid"] = MultiscalesUuid, ["name"] = "multiscales" },
        ];

    public static Dictionary<string, byte[]> BuildV2MultiscaleGroupPyramid(GeoZarrFixtureSpec spec, string variableName)
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var levels = spec.LevelCount > 0 ? spec.LevelCount : 3;
        var layout = new List<object>(levels);

        objects[spec.Root + "/.zgroup"] = Encoding.UTF8.GetBytes("{\"zarr_format\":2}");
        for (var level = 0; level < levels; level++)
        {
            var factor = 1 << level;
            var rows = Math.Max(1, spec.BaseRows / factor);
            var cols = Math.Max(1, spec.BaseCols / factor);
            var chunkRows = Math.Min(spec.ChunkSize, rows);
            var chunkCols = Math.Min(spec.ChunkSize, cols);
            var asset = "r" + level.ToString(CultureInfo.InvariantCulture);

            layout.Add(BuildV2LayoutEntry(level, asset));
            WriteV2LevelGroup(objects, (spec.Root, variableName), (level, asset, rows, cols, chunkRows, chunkCols));
        }

        objects[spec.Root + "/.zattrs"] = JsonSerializer.SerializeToUtf8Bytes(BuildV2RootAttributes(spec, layout));
        return objects;
    }

    private static Dictionary<string, object> BuildV2LayoutEntry(int level, string asset)
        => level == 0
            ? new Dictionary<string, object> { ["asset"] = asset }
            : new Dictionary<string, object>
            {
                ["asset"] = asset,
                ["derived_from"] = "r" + (level - 1).ToString(CultureInfo.InvariantCulture),
                ["resampling_method"] = "bilinear",
                ["transform"] = new Dictionary<string, object> { ["scale"] = ScaleByTwo },
            };

    private static void WriteV2LevelGroup(
        Dictionary<string, byte[]> objects,
        (string Root, string VariableName) target,
        (int Level, string Asset, int Rows, int Cols, int ChunkRows, int ChunkCols) info)
    {
        var groupRoot = target.Root + "/" + info.Asset;
        objects[groupRoot + "/.zgroup"] = Encoding.UTF8.GetBytes("{\"zarr_format\":2}");
        objects[groupRoot + "/.zattrs"] = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["variables"] = new[] { target.VariableName },
            ["spatial:shape"] = new[] { info.Rows, info.Cols },
        });

        var arrayRoot = groupRoot + "/" + target.VariableName;
        var zarray = new Dictionary<string, object?>
        {
            ["zarr_format"] = 2,
            ["shape"] = new[] { info.Rows, info.Cols },
            ["chunks"] = new[] { info.ChunkRows, info.ChunkCols },
            ["dtype"] = "<f4",
            ["order"] = "C",
            ["compressor"] = null,
            ["fill_value"] = "NaN",
            ["filters"] = null,
        };
        objects[arrayRoot + "/.zarray"] = JsonSerializer.SerializeToUtf8Bytes(zarray);
        objects[arrayRoot + "/.zattrs"] = Encoding.UTF8.GetBytes("{\"_ARRAY_DIMENSIONS\":[\"y\",\"x\"]}");
        WriteV2Float32Chunks(objects, arrayRoot, (info.Level, info.Rows, info.Cols, info.ChunkRows, info.ChunkCols));
    }

    private static Dictionary<string, object> BuildV2RootAttributes(GeoZarrFixtureSpec spec, List<object> layout)
    {
        var baseResX = (spec.XMax - spec.XMin) / spec.BaseCols;
        var baseResY = (spec.YMax - spec.YMin) / spec.BaseRows;
        return new Dictionary<string, object>
        {
            ["zarr_conventions"] = BuildConventionsList(),
            ["proj:code"] = $"EPSG:{spec.Srid.ToString(CultureInfo.InvariantCulture)}",
            ["spatial:dimensions"] = SpatialDimsYx,
            ["spatial:transform"] = new[] { baseResX, 0.0, spec.XMin, 0.0, -baseResY, spec.YMax },
            ["spatial:bbox"] = new[] { spec.XMin, spec.YMin, spec.XMax, spec.YMax },
            ["multiscales"] = new Dictionary<string, object> { ["layout"] = layout },
        };
    }

    private static void WriteV3LevelArray(
        Dictionary<string, byte[]> objects,
        GeoZarrFixtureSpec spec,
        (int Level, string Asset, int Rows, int Cols, int ChunkRows, int ChunkCols) info)
    {
        var arrayRoot = spec.Root + "/" + info.Asset;
        objects[arrayRoot + "/zarr.json"] = JsonSerializer.SerializeToUtf8Bytes(BuildV3ArrayNode(spec, info));
        WriteV3GzipChunks(objects, arrayRoot, (info.Level, info.Rows, info.Cols, info.ChunkRows, info.ChunkCols));
    }

    private static Dictionary<string, object> BuildV3ArrayNode(
        GeoZarrFixtureSpec spec,
        (int Level, string Asset, int Rows, int Cols, int ChunkRows, int ChunkCols) info)
    {
        var resX = (spec.XMax - spec.XMin) / info.Cols;
        var resY = (spec.YMax - spec.YMin) / info.Rows;
        return new Dictionary<string, object>
        {
            ["zarr_format"] = 3,
            ["node_type"] = "array",
            ["shape"] = new[] { info.Rows, info.Cols },
            ["data_type"] = "float32",
            ["chunk_grid"] = new Dictionary<string, object>
            {
                ["name"] = "regular",
                ["configuration"] = new Dictionary<string, object> { ["chunk_shape"] = new[] { info.ChunkRows, info.ChunkCols } },
            },
            ["chunk_key_encoding"] = new Dictionary<string, object>
            {
                ["name"] = "default",
                ["configuration"] = new Dictionary<string, object> { ["separator"] = "/" },
            },
            ["fill_value"] = "NaN",
            ["codecs"] = BuildV3GzipCodecs(),
            ["dimension_names"] = SpatialDimsYx,
            ["attributes"] = new Dictionary<string, object>
            {
                ["spatial:dimensions"] = SpatialDimsYx,
                ["spatial:shape"] = new[] { info.Rows, info.Cols },
                ["spatial:transform"] = new[] { resX, 0.0, spec.XMin, 0.0, -resY, spec.YMax },
                ["spatial:bbox"] = new[] { spec.XMin, spec.YMin, spec.XMax, spec.YMax },
            },
        };
    }

    private static object[] BuildV3GzipCodecs()
        =>
        [
            new Dictionary<string, object> { ["name"] = "bytes", ["configuration"] = new Dictionary<string, object> { ["endian"] = "little" } },
            new Dictionary<string, object> { ["name"] = "gzip", ["configuration"] = new Dictionary<string, object> { ["level"] = 1 } },
        ];

    private static void WriteV3GzipChunks(
        Dictionary<string, byte[]> objects,
        string arrayRoot,
        (int Level, int Rows, int Cols, int ChunkRows, int ChunkCols) info)
    {
        var chunkRowCount = (info.Rows + info.ChunkRows - 1) / info.ChunkRows;
        var chunkColCount = (info.Cols + info.ChunkCols - 1) / info.ChunkCols;
        for (var cr = 0; cr < chunkRowCount; cr++)
        {
            for (var cc = 0; cc < chunkColCount; cc++)
            {
                var raw = BuildFloat32Chunk(info.Level, (cr * info.ChunkRows, cc * info.ChunkCols, info.Rows, info.Cols, info.ChunkRows, info.ChunkCols));
                using var ms = new MemoryStream();
                using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gzip.Write(raw, 0, raw.Length);
                }

                objects[$"{arrayRoot}/c/{cr.ToString(CultureInfo.InvariantCulture)}/{cc.ToString(CultureInfo.InvariantCulture)}"] = ms.ToArray();
            }
        }
    }

    private static void WriteV2Float32Chunks(
        Dictionary<string, byte[]> objects,
        string arrayRoot,
        (int Level, int Rows, int Cols, int ChunkRows, int ChunkCols) info)
    {
        var chunkRowCount = (info.Rows + info.ChunkRows - 1) / info.ChunkRows;
        var chunkColCount = (info.Cols + info.ChunkCols - 1) / info.ChunkCols;
        for (var cr = 0; cr < chunkRowCount; cr++)
        {
            for (var cc = 0; cc < chunkColCount; cc++)
            {
                var raw = BuildFloat32Chunk(info.Level, (cr * info.ChunkRows, cc * info.ChunkCols, info.Rows, info.Cols, info.ChunkRows, info.ChunkCols));
                objects[$"{arrayRoot}/{cr.ToString(CultureInfo.InvariantCulture)}.{cc.ToString(CultureInfo.InvariantCulture)}"] = raw;
            }
        }
    }

    private static byte[] BuildFloat32Chunk(
        int level,
        (int StartRow, int StartCol, int Rows, int Cols, int ChunkRows, int ChunkCols) grid)
    {
        var raw = new byte[grid.ChunkRows * grid.ChunkCols * sizeof(float)];
        for (var r = 0; r < grid.ChunkRows; r++)
        {
            for (var c = 0; c < grid.ChunkCols; c++)
            {
                var gr = grid.StartRow + r;
                var gc = grid.StartCol + c;
                var value = gr < grid.Rows && gc < grid.Cols ? (level * 10000f) + (gr * 100f) + gc : float.NaN;
                var offset = (r * grid.ChunkCols + c) * sizeof(float);
                Buffer.BlockCopy(BitConverter.GetBytes(value), 0, raw, offset, sizeof(float));
            }
        }

        return raw;
    }
}
