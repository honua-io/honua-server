// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using FluentAssertions;
using Honua.Tests.ParquetUnitSupport;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols;

public sealed partial class LineDirectionOtherFormatsTests
{
    private static readonly WKBReader WkbReader = new();
    private static readonly WKTReader WktReader = new();

    private static List<(double X, double Y)[]> DecodeFeatureServerJson(byte[] bytes)
    {
        var parts = new List<(double X, double Y)[]>();
        using var document = JsonDocument.Parse(bytes);
        foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
        {
            foreach (var path in feature.GetProperty("geometry").GetProperty("paths").EnumerateArray())
            {
                parts.Add(path.EnumerateArray().Select(point => (point[0].GetDouble(), point[1].GetDouble())).ToArray());
            }
        }

        return parts;
    }

    private static List<(double X, double Y)[]> DecodeGeoJson(byte[] bytes)
    {
        var parts = new List<(double X, double Y)[]>();
        using var document = JsonDocument.Parse(bytes);
        foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
        {
            var geometry = feature.GetProperty("geometry");
            switch (geometry.GetProperty("type").GetString())
            {
                case "LineString":
                    parts.Add(geometry.GetProperty("coordinates").EnumerateArray()
                        .Select(point => (point[0].GetDouble(), point[1].GetDouble())).ToArray());
                    break;
                case "MultiLineString":
                    foreach (var part in geometry.GetProperty("coordinates").EnumerateArray())
                    {
                        parts.Add(part.EnumerateArray()
                            .Select(point => (point[0].GetDouble(), point[1].GetDouble())).ToArray());
                    }
                    break;
            }
        }

        return parts;
    }

    private static List<(double X, double Y)[]> DecodeParquet(byte[] bytes)
    {
        using var reader = ArrowParquetTestReader.Open(bytes);
        using var stream = reader.GetRecordBatchReader();
        var geometries = new List<Geometry?>();
        while (stream.ReadNextRecordBatchAsync().AsTask().GetAwaiter().GetResult() is { } batch)
        {
            using (batch)
            {
                AddWkbColumnGeometries(batch, geometries);
            }
        }

        return DecodeGeometries(geometries);
    }

    private static List<(double X, double Y)[]> DecodeArrow(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new ArrowStreamReader(stream);
        var geometries = new List<Geometry?>();
        while (reader.ReadNextRecordBatch() is { } batch)
        {
            using (batch)
            {
                AddWkbColumnGeometries(batch, geometries);
            }
        }

        return DecodeGeometries(geometries);
    }

    private static void AddWkbColumnGeometries(RecordBatch batch, List<Geometry?> geometries)
    {
        var index = batch.Schema.GetFieldIndex("geometry");
        index.Should().BeGreaterThanOrEqualTo(0, "geometry column must be present");
        var column = batch.Column(index);
        for (var row = 0; row < batch.Length; row++)
        {
            var wkb = column switch
            {
                BinaryArray binary => binary.IsNull(row) ? null : binary.GetBytes(row).ToArray(),
                LargeBinaryArray largeBinary => largeBinary.IsNull(row) ? null : largeBinary.GetBytes(row).ToArray(),
                _ => throw new NotSupportedException($"Unexpected geometry column array type {column.GetType().Name}.")
            };
            geometries.Add(wkb is null ? null : WkbReader.Read(wkb));
        }
    }

    private static List<(double X, double Y)[]> DecodeCsv(byte[] bytes)
    {
        var lines = Encoding.UTF8.GetString(bytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var header = ParseCsvRow(lines[0]);
        var wktIndex = System.Array.FindIndex(header, name => string.Equals(name, "WKT", StringComparison.OrdinalIgnoreCase));
        wktIndex.Should().BeGreaterThanOrEqualTo(0);
        return DecodeGeometries(lines.Skip(1).Select(line => WktReader.Read(ParseCsvRow(line)[wktIndex])));
    }

    private static string[] ParseCsvRow(string row)
    {
        var cells = new List<string>();
        var index = 0;
        while (index <= row.Length)
        {
            var (value, nextIndex) = ReadCsvCell(row, index);
            cells.Add(value);
            if (nextIndex > row.Length)
            {
                break;
            }

            index = nextIndex;
        }

        return cells.ToArray();
    }

    private static (string Value, int NextIndex) ReadCsvCell(string row, int start)
    {
        if (start < row.Length && row[start] == '"')
        {
            return ReadQuotedCsvCell(row, start + 1);
        }

        var comma = row.IndexOf(',', start);
        return comma < 0
            ? (row[start..], row.Length + 1)
            : (row[start..comma], comma + 1);
    }

    private static (string Value, int NextIndex) ReadQuotedCsvCell(string row, int start)
    {
        var builder = new StringBuilder();
        for (var i = start; i < row.Length; i++)
        {
            if (row[i] != '"')
            {
                builder.Append(row[i]);
                continue;
            }

            if (i + 1 < row.Length && row[i + 1] == '"')
            {
                builder.Append('"');
                i++;
                continue;
            }

            return (builder.ToString(), i + 2);
        }

        return (builder.ToString(), row.Length + 1);
    }

    private static List<(double X, double Y)[]> DecodeShapefile(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entry = zip.Entries.Single(candidate => candidate.FullName.EndsWith(".shp", StringComparison.OrdinalIgnoreCase));
        using var buffer = new MemoryStream();
        using (var entryStream = entry.Open())
        {
            entryStream.CopyTo(buffer);
        }

        var data = buffer.ToArray();
        var parts = new List<(double X, double Y)[]>();
        // Standard shapefile main file: 100-byte header followed by records with 8-byte big-endian headers.
        var offset = 100;
        while (offset + 8 <= data.Length)
        {
            var contentLengthBytes = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset + 4, 4)) * 2;
            var record = data.AsSpan(offset + 8, contentLengthBytes);
            offset += 8 + contentLengthBytes;

            var shapeType = BinaryPrimitives.ReadInt32LittleEndian(record[..4]);
            if (shapeType is not (3 or 13 or 23)) // PolyLine, PolyLineZ, PolyLineM
            {
                continue;
            }

            ReadShapefilePolyLineParts(record, parts);
        }

        return parts;
    }

    private static void ReadShapefilePolyLineParts(ReadOnlySpan<byte> record, List<(double X, double Y)[]> parts)
    {
        var numParts = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(36, 4));
        var numPoints = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(40, 4));
        var partStarts = new int[numParts + 1];
        for (var p = 0; p < numParts; p++)
        {
            partStarts[p] = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(44 + (p * 4), 4));
        }

        partStarts[numParts] = numPoints;
        var pointsOffset = 44 + (numParts * 4);
        for (var p = 0; p < numParts; p++)
        {
            var start = partStarts[p];
            var count = partStarts[p + 1] - start;
            var part = new (double X, double Y)[count];
            for (var i = 0; i < count; i++)
            {
                var xyOffset = pointsOffset + ((start + i) * 16);
                part[i] = (
                    BinaryPrimitives.ReadDoubleLittleEndian(record.Slice(xyOffset, 8)),
                    BinaryPrimitives.ReadDoubleLittleEndian(record.Slice(xyOffset + 8, 8)));
            }

            parts.Add(part);
        }
    }

    private static async Task<List<(double X, double Y)[]>> DecodeGeoPackageAsync(byte[] bytes)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-line-order-{Guid.NewGuid():N}.gpkg");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync();
            await using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText = "SELECT table_name FROM gpkg_contents WHERE data_type = 'features'";
            var table = (string)(await tableCommand.ExecuteScalarAsync())!;
            await using var geomColumnCommand = connection.CreateCommand();
            geomColumnCommand.CommandText = "SELECT column_name FROM gpkg_geometry_columns WHERE table_name = @table";
            geomColumnCommand.Parameters.AddWithValue("@table", table);
            var geomColumn = (string)(await geomColumnCommand.ExecuteScalarAsync())!;
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT \"{geomColumn}\" FROM \"{table}\"";
            await using var reader = await command.ExecuteReaderAsync();
            var geometries = new List<Geometry?>();
            while (await reader.ReadAsync())
            {
                geometries.Add(WkbReader.Read(StripGeoPackageHeader((byte[])reader.GetValue(0))));
            }

            return DecodeGeometries(geometries);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static byte[] StripGeoPackageHeader(byte[] blob)
    {
        blob[0].Should().Be((byte)'G');
        blob[1].Should().Be((byte)'P');
        var envelopeIndicator = (blob[3] >> 1) & 0x07;
        var envelopeLength = envelopeIndicator switch
        {
            0 => 0,
            1 => 32,
            2 or 3 => 48,
            4 => 64,
            _ => throw new InvalidOperationException($"Unsupported GeoPackage envelope indicator {envelopeIndicator}.")
        };
        return blob[(8 + envelopeLength)..];
    }
}
