// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Apache.Arrow;
using Apache.Arrow.Types;
using DuckDB.NET.Data;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using Honua.Tests.ParquetUnitSupport;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using StoredFeature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportFeatureCaptureTests
{
    [UnitTest]
    public async Task Read_DuplicateIdentityValues_IsRefused()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = true },
                new MetadataV2Field { Name = "tmk", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Polygon,
                PrimaryGeometryField = "shape"
            }
        };
        var fields = ExportFields.Resolve(resource, "tmk");
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, [
                Feature("111"),
                Feature("111")
            ]));

        var read = () => ExportFeatureCapture.ReadAsync(reader, 7, fields, CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("*Identity field 'tmk' must hold a unique, non-empty value for every feature.*");
    }

    [UnitTest]
    public async Task EncodeGeoParquet_ObjectIdIdentity_WritesTextIdsWithBloomFilterAndKeepsZ()
    {
        var fields = ExportFields.Resolve(PipeInverts, "objectid");
        var capture = await CaptureAsync(fields, PointZ(11, -155.08, 19.72, 4.5), PointZ(12, -155.07, 19.73, -2.25));

        var parquet = await EncodeAsync(capture, fields);

        using var reader = ArrowParquetTestReader.Open(parquet);
        reader.Schema.GetFieldByName("objectid").DataType.Should().BeOfType<StringType>(
            "the descriptor declares the object id identity as text");
        var rows = await ReadRowsAsync(reader);
        rows.Select(row => row.Id).Should().BeEquivalentTo("11", "12");
        rows.Select(row => row.Z).Should().BeEquivalentTo(new[] { 4.5, -2.25 });

        await using var probe = await ParquetProbe.OpenAsync(parquet);
        (await probe.GeoMetadataAsync()).Should().Contain("\"Point Z\"");
        (await probe.RowGroupsWithBloomFilterAsync("objectid")).Should().Be(await probe.RowGroupCountAsync());
        (await probe.BloomExcludesAsync("objectid", "12")).Should().BeFalse();
        (await probe.BloomExcludesAsync("objectid", "99")).Should().BeTrue();
    }

    [UnitTest]
    public async Task EncodeGeoParquet_TextIdentity_WritesBloomFilterOnTheIdentityColumn()
    {
        var fields = ExportFields.Resolve(PipeInverts, "tmk");
        var capture = await CaptureAsync(fields, PointZ(1, -155.08, 19.72, 0, "3-1-001"), PointZ(2, -155.07, 19.73, 0, "3-1-002"));

        var parquet = await EncodeAsync(capture, fields);

        await using var probe = await ParquetProbe.OpenAsync(parquet);
        (await probe.RowGroupsWithBloomFilterAsync("tmk")).Should().Be(await probe.RowGroupCountAsync());
        (await probe.BloomExcludesAsync("tmk", "3-1-002")).Should().BeFalse();
        (await probe.BloomExcludesAsync("tmk", "3-1-999")).Should().BeTrue();
    }

    private static readonly MetadataV2Object PipeInverts = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "inverts", Name = "inverts" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "tmk", Type = MetadataV2FieldType.String, Nullable = true },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
            PrimaryGeometryField = "shape"
        }
    };

    private static Task<ExportFeatureCapture> CaptureAsync(ExportFields fields, params Feature[] features)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(features.Length, [.. features]));
        return ExportFeatureCapture.ReadAsync(reader, 7, fields, CancellationToken.None);
    }

    private static Task<byte[]> EncodeAsync(ExportFeatureCapture capture, ExportFields fields)
        => capture.EncodeGeoParquetAsync(
            new ExportParquetEncoding(PipeInverts, fields, new LimitsOptions()) { FileMetadata = new Dictionary<string, string>() },
            CancellationToken.None);

    private static Feature PointZ(long id, double x, double y, double z, string? tmk = null)
    {
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true)
            .Write(new GeometryFactory().CreatePoint(new CoordinateZ(x, y, z)));
        var attributes = new Dictionary<string, object?> { ["objectid"] = id };
        if (tmk is not null)
        {
            attributes["tmk"] = tmk;
        }

        return StoredFeature.Create(id, wkb, attributes.ToImmutableDictionary());
    }

    private static async Task<List<(string Id, double Z)>> ReadRowsAsync(ParquetSharp.Arrow.FileReader reader)
    {
        var rows = new List<(string Id, double Z)>();
        using var batches = reader.GetRecordBatchReader();
        while (await batches.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                var ids = (StringArray)batch.Column("objectid");
                var geometries = (BinaryArray)batch.Column("geometry");
                for (var i = 0; i < batch.Length; i++)
                {
                    rows.Add((ids.GetString(i), new WKBReader().Read(geometries.GetBytes(i).ToArray()).Coordinate.Z));
                }
            }
        }

        return rows;
    }

    // DuckDB reads Parquet Bloom filters independently of the writer.
    private sealed class ParquetProbe : IAsyncDisposable
    {
        private readonly string _path;
        private readonly DuckDBConnection _connection;

        private ParquetProbe(string path, DuckDBConnection connection)
        {
            _path = path;
            _connection = connection;
        }

        public static async Task<ParquetProbe> OpenAsync(byte[] parquet)
        {
            var path = Path.Combine(Path.GetTempPath(), $"export-{Guid.NewGuid():N}.parquet");
            await File.WriteAllBytesAsync(path, parquet);
            var connection = new DuckDBConnection("Data Source=:memory:");
            await connection.OpenAsync();
            return new ParquetProbe(path, connection);
        }

        public Task<string> GeoMetadataAsync()
            => ScalarAsync<string>($"SELECT decode(value) FROM parquet_kv_metadata('{_path}') WHERE decode(key) = 'geo'");

        public Task<long> RowGroupCountAsync()
            => ScalarAsync<long>($"SELECT count(*) FROM parquet_metadata('{_path}') WHERE path_in_schema = 'geometry'");

        public Task<long> RowGroupsWithBloomFilterAsync(string column)
            => ScalarAsync<long>(
                $"SELECT count(*) FROM parquet_metadata('{_path}') WHERE path_in_schema = '{column}' AND bloom_filter_offset IS NOT NULL");

        public Task<bool> BloomExcludesAsync(string column, string value)
            => ScalarAsync<bool>($"SELECT bool_and(bloom_filter_excludes) FROM parquet_bloom_probe('{_path}', '{column}', '{value}')");

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            File.Delete(_path);
        }

        private async Task<T> ScalarAsync<T>(string sql)
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static Feature Feature(string tmk) => new()
    {
        Id = 1,
        Geometry = null,
        Attributes = new Dictionary<string, object?> { ["tmk"] = tmk }.ToImmutableDictionary()
    };
}
