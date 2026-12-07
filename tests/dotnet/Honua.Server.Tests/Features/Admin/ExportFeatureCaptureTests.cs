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
    private static readonly MetadataV2Object Parcels = new()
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

    [UnitTest]
    public async Task Read_DuplicateIdentityValues_IsRefused()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, [Feature(1, "111"), Feature(2, "111")]));

        var read = () => ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("*Identity field 'tmk' must hold a unique, non-empty value for every feature.*");
    }

    [UnitTest]
    public async Task Read_ObjectIdIdentity_WritesTextIdsWithBloomFilterAndKeepsZ()
    {
        var fields = ExportFields.Resolve(PipeInverts, "objectid");
        await using var capture = await CapturePipeInvertsAsync(
            fields, PointZ(11, (-155.08, 19.72, 4.5)), PointZ(12, (-155.07, 19.73, -2.25)));

        var parquet = await ReadAllBytesAsync(capture.GeoParquet);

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
    public async Task Read_TextIdentity_WritesBloomFilterOnTheIdentityColumn()
    {
        var fields = ExportFields.Resolve(PipeInverts, "tmk");
        await using var capture = await CapturePipeInvertsAsync(
            fields, PointZ(1, (-155.08, 19.72, 0), "3-1-001"), PointZ(2, (-155.07, 19.73, 0), "3-1-002"));

        var parquet = await ReadAllBytesAsync(capture.GeoParquet);

        await using var probe = await ParquetProbe.OpenAsync(parquet);
        (await probe.RowGroupsWithBloomFilterAsync("tmk")).Should().Be(await probe.RowGroupCountAsync());
        (await probe.BloomExcludesAsync("tmk", "3-1-002")).Should().BeFalse();
        (await probe.BloomExcludesAsync("tmk", "3-1-999")).Should().BeTrue();
    }

    [UnitTest]
    public async Task Read_LayerOverTheFeatureCap_IsRefusedBeforeAnyRowIsRead()
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();
        reader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(600_000L);

        var read = () => ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("Export supports at most 500000 features per layer; this layer has 600000.");
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        ((IStreamingFeatureStore)reader).DidNotReceive()
            .StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Read_StreamingReader_ReadsOneCursorUnderTheJobBudgetAndKeepsOnlyAThumbnailSample()
    {
        const int featureCount = 25_000;
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();
        reader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns((long)featureCount);
        var streamed = default(FeatureQuery);
        ((IStreamingFeatureStore)reader).StreamFeaturesAsync(7, Arg.Do<FeatureQuery>(query => streamed = query), Arg.Any<CancellationToken>())
            .Returns(ParcelSquares(featureCount));

        await using var capture = await ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        streamed.StatementBudget.Should().Be(ExportFeatureCapture.ReadBudget);
        capture.FeatureCount.Should().Be(featureCount);
        capture.ThumbnailFeatures.Count.Should().BeLessThanOrEqualTo(ExportThumbnail.MaxFeatures);
        capture.ThumbnailFeatures[^1].Id.Should().BeGreaterThan(featureCount - 3, "the sample spreads over the whole layer");
        capture.Bounds.Should().Equal(0, 0, featureCount, 1);
        capture.GeoParquet.Position.Should().Be(0);
        capture.GeoParquet.Length.Should().BeGreaterThan(0);
    }

    private static Task<ExportFeatureCapture> CapturePipeInvertsAsync(ExportFields fields, params Feature[] features)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns((long)features.Length);
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(features.Length, [.. features]));
        return ExportFeatureCapture.ReadAsync(new ExportCaptureSource
        {
            Reader = reader,
            StorageLayerId = 7,
            Resource = PipeInverts,
            Fields = fields,
            Limits = new LimitsOptions(),
            FileMetadata = ImmutableDictionary<string, string>.Empty
        }, CancellationToken.None);
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        stream.Position = 0;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static ExportCaptureSource Source(IFeatureReader reader) => new()
    {
        Reader = reader,
        StorageLayerId = 7,
        Resource = Parcels,
        Fields = ExportFields.Resolve(Parcels, "tmk"),
        Limits = new LimitsOptions(),
        FileMetadata = ImmutableDictionary<string, string>.Empty
    };

    private static Feature PointZ(long id, (double X, double Y, double Z) point, string? tmk = null)
    {
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true)
            .Write(new GeometryFactory().CreatePoint(new CoordinateZ(point.X, point.Y, point.Z)));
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

    private static async IAsyncEnumerable<Feature> ParcelSquares(int count)
    {
        var writer = new WKBWriter();
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        for (var id = 1; id <= count; id++)
        {
            await Task.Yield();
            var square = factory.ToGeometry(new Envelope(id - 1, id, 0, 1));
            yield return Feature(id, $"tmk-{id}") with { Geometry = writer.Write(square) };
        }
    }

    private static Feature Feature(long id, string tmk) => new()
    {
        Id = id,
        Geometry = null,
        Attributes = new Dictionary<string, object?> { ["objectid"] = id, ["tmk"] = tmk }.ToImmutableDictionary()
    };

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
            var path = Path.Join(Path.GetTempPath(), $"export-{Guid.NewGuid():N}.parquet");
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
}
