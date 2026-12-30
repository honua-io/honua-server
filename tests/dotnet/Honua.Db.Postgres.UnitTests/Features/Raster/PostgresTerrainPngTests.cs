// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Unit")]
public sealed class PostgresTerrainPngTests
{
    [UnitTest]
    public void TerrainPng_RoundTripsMissingAndFiniteElevationPixelsWithDistinctAlpha()
    {
        double?[] elevations = [null, 0, -17.25, -10000, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 123.4];
        byte[] rgba = new byte[elevations.Length * 4];
        for (var index = 0; index < elevations.Length; index++)
        {
            PostgresTerrainTileService.WriteTerrainPixel(rgba.AsSpan(index * 4, 4), elevations[index]);
        }

        var png = PostgresTerrainTileService.PngEncoder.EncodeRgba(rgba, 4, 2);
        var decoded = MiniPngDecoder.Decode(png);

        decoded.Width.Should().Be(4);
        decoded.Height.Should().Be(2);
        // Literal Terrain-RGB samples, independently checked after PNG inflate.
        // Missing samples are transparent; valid -10000 remains opaque black.
        decoded.Rgba.Should().Equal(new byte[]
        {
            0, 0, 0, 0, 1, 134, 160, 255, 1, 133, 244, 255, 0, 0, 0, 255,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 139, 114, 255
        });

        // Stock QGIS 3.44.14 Terrain-RGB interpretation uses alpha to distinguish
        // missing data, then applies this RGB decoding formula to opaque pixels.
        for (var index = 0; index < elevations.Length; index++)
        {
            var pixel = decoded.Pixel(index % 4, index / 4);
            var nativeValue = pixel.A == 255
                ? -10000 + (pixel.R * 65536d + pixel.G * 256d + pixel.B) * 0.1
                : double.NaN;
            if (elevations[index] is { } elevation && double.IsFinite(elevation))
            {
                nativeValue.Should().BeApproximately(elevation, 0.051);
            }
            else
            {
                double.IsNaN(nativeValue).Should().BeTrue();
            }
        }
    }

    [UnitTest]
    public void TerrainPng_EmptyCoverageIsTransparentForEveryPixel()
    {
        var decoded = MiniPngDecoder.Decode(PostgresTerrainTileService.PngEncoder.EncodeRgba(new byte[4 * 3 * 4], 4, 3));

        decoded.Width.Should().Be(4);
        decoded.Height.Should().Be(3);
        decoded.Rgba.Should().OnlyContain(value => value == 0);
    }

    [UnitTest]
    public void TerrainPng_RejectsRgbBufferThatWouldDiscardAlpha()
    {
        Action encode = () => PostgresTerrainTileService.PngEncoder.EncodeRgba(new byte[4 * 3 * 3], 4, 3);

        encode.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void EmptyTerrainRgbPng_IsPrecomputedTransparent256x256Png()
    {
        var decoded = MiniPngDecoder.Decode(PostgresTerrainTileService.EmptyTerrainRgbPng);

        decoded.Width.Should().Be(TerrainRgbEncoding.TileSize);
        decoded.Height.Should().Be(TerrainRgbEncoding.TileSize);
        decoded.Rgba.Should().OnlyContain(static value => value == 0);
    }

    [UnitTest]
    public async Task GetTerrainRgbTileAsync_UnsupportedSource_FailsWithoutOpeningBoundsQueryConnection()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns([new RasterInfo { Id = 1, LayerId = 1, Name = "rgb", Width = 10, Height = 10, BandCount = 3, Srid = 4326, PixelType = "8BUI" }]);

        var service = new PostgresTerrainTileService(
            connectionProvider,
            crsRegistry,
            rasterStore,
            NullLogger<PostgresTerrainTileService>.Instance);

        var act = () => service.GetTerrainRgbTileAsync(new TerrainTileRequest
        {
            LayerId = 1,
            Z = 0,
            X = 0,
            Y = 0
        });

        await act.Should().ThrowAsync<TerrainTileException>();
        await connectionProvider.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    [UnitTest]
    public async Task GetTerrainRgbTileAsync_ProjectedCrsAtLowZoom_TransformsRasterHullInsteadOfTileBounds()
    {
        var executedSql = new List<string>();
        var connection = new RecordingConnection(executedSql);
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(connection);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(32610, Arg.Any<CancellationToken>()).Returns(true);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns([new RasterInfo { Id = 1, LayerId = 1, Name = "utm", Width = 10, Height = 10, BandCount = 1, Srid = 32610, PixelType = "32BF" }]);

        var service = new PostgresTerrainTileService(
            connectionProvider, crsRegistry, rasterStore, NullLogger<PostgresTerrainTileService>.Instance);

        var result = await service.GetTerrainRgbTileAsync(new TerrainTileRequest { LayerId = 1, Z = 0, X = 0, Y = 0 });

        result.IsAllNoData.Should().BeTrue();
        executedSql.Should().ContainSingle();
        executedSql[0].Should().Contain("ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, 4326)");
        executedSql[0].Should().Contain("ST_WrapX");
        executedSql[0].Should().NotContain("ST_Transform(convex_hull, 3857)");
        executedSql[0].Should().NotContain("ST_Transform(tb.geom, srid)");
    }

    [UnitTest]
    public async Task GetTerrainRgbTileAsync_PolarGeographicDem_ClipsWebMercatorFootprintBeforeTransform()
    {
        var executedSql = new List<string>();
        var connectionProvider = CreateSequencedConnectionProvider(executedSql, [1L]);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns([new RasterInfo { Id = 1, LayerId = 1, Name = "polar-4326", Width = 10, Height = 10, BandCount = 1, Srid = 4326, PixelType = "32BF" }]);

        var service = new PostgresTerrainTileService(
            connectionProvider, crsRegistry, rasterStore, NullLogger<PostgresTerrainTileService>.Instance);

        await service.GetTerrainRgbTileAsync(new TerrainTileRequest { LayerId = 1, Z = 0, X = 0, Y = 0 });

        executedSql.Should().HaveCount(2);
        executedSql[1].Should().Contain("ST_ClipByBox2D(ST_Envelope(g), ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, 4326))");
        executedSql[1].Should().Contain("ST_ClipByBox2D(g, ST_MakeEnvelope(-180, -85.0511287798066, 180, 85.0511287798066, 4326))");
        executedSql[1].Should().NotContain("ST_Intersection(");
        executedSql[1].Should().NotContain("ST_Transform(r.convex_hull, 3857)");
    }

    [UnitTest]
    public async Task GetGeographicElevationGridAsync_ProjectedCrsAtLowZoom_TransformsRasterHullInsteadOfTileBounds()
    {
        var executedSql = new List<string>();
        var connection = new RecordingConnection(executedSql);
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(connection);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(32610, Arg.Any<CancellationToken>()).Returns(true);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns([new RasterInfo { Id = 1, LayerId = 1, Name = "utm", Width = 10, Height = 10, BandCount = 1, Srid = 32610, PixelType = "32BF" }]);

        var service = new PostgresTerrainTileService(
            connectionProvider, crsRegistry, rasterStore, NullLogger<PostgresTerrainTileService>.Instance);

        var result = await service.GetGeographicElevationGridAsync(new TerrainGeographicGridRequest
        {
            LayerId = 1,
            Z = 0,
            X = 0,
            Y = 0,
            GridSize = 2
        });

        result.IsAllNoData.Should().BeTrue();
        executedSql.Should().ContainSingle();
        executedSql[0].Should().Contain("ST_Segmentize");
        executedSql[0].Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        executedSql[0].Should().NotContain("ST_Transform(convex_hull, 4326)");
        executedSql[0].Should().NotContain("ST_Transform(tb.geom_4326, srid)");
    }

    [UnitTest]
    public async Task GetGeographicElevationGridAsync_ProjectedCrsSampling_UsesDensifiedSplitFootprintForHullEnvelope()
    {
        var executedSql = new List<string>();
        var connectionProvider = CreateSequencedConnectionProvider(executedSql, [1L]);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(32632, Arg.Any<CancellationToken>()).Returns(true);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns([new RasterInfo { Id = 1, LayerId = 1, Name = "utm-32n", Width = 10, Height = 10, BandCount = 1, Srid = 32632, PixelType = "32BF" }]);

        var service = new PostgresTerrainTileService(
            connectionProvider, crsRegistry, rasterStore, NullLogger<PostgresTerrainTileService>.Instance);

        await service.GetGeographicElevationGridAsync(new TerrainGeographicGridRequest
        {
            LayerId = 1,
            Z = 0,
            X = 0,
            Y = 0,
            GridSize = 2
        });

        executedSql.Should().HaveCount(2);
        executedSql[1].Should().Contain("ST_Segmentize");
        executedSql[1].Should().Contain("ST_WrapX(s, 180.0, -360.0)");
        executedSql[1].Should().NotContain("ST_Transform(r.convex_hull, 4326)");
    }

    private static IAdoNetDatabaseConnectionProvider CreateSequencedConnectionProvider(List<string> sql, long[] candidateRasterIds)
    {
        var queryIndex = 0;
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var idsForCall = queryIndex++ == 0 ? candidateRasterIds : [];
                return new RecordingConnection(sql, idsForCall);
            });
        return connectionProvider;
    }

    private sealed class RecordingConnection(List<string> sql, long[]? rasterIds = null) : System.Data.Common.DbConnection
    {
        private string _connectionString = string.Empty;
        [AllowNull]
        public override string ConnectionString { get => _connectionString; set => _connectionString = value ?? string.Empty; }
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "16";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
            => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new RecordingCommand(sql, rasterIds ?? []);
    }

    private sealed class RecordingCommand(List<string> sql, long[] rasterIds) : System.Data.Common.DbCommand
    {
        private readonly System.Data.Common.DbParameterCollection _parameters = new RecordingParameterCollection();
        private string _commandText = string.Empty;
        [AllowNull]
        public override string CommandText { get => _commandText; set => _commandText = value ?? string.Empty; }
        public override int CommandTimeout { get; set; }
        public override System.Data.CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
        protected override System.Data.Common.DbConnection? DbConnection { get; set; }
        protected override System.Data.Common.DbParameterCollection DbParameterCollection => _parameters;
        protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override System.Data.Common.DbParameter CreateDbParameter() => new RecordingParameter();
        protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
        {
            sql.Add(CommandText);
            var table = new System.Data.DataTable();
            if (rasterIds.Length > 0)
            {
                table.Columns.Add("id", typeof(long));
                foreach (var id in rasterIds)
                {
                    table.Rows.Add(id);
                }
            }

            return table.CreateDataReader();
        }
    }

    private sealed class RecordingParameter : System.Data.Common.DbParameter
    {
        public override System.Data.DbType DbType { get; set; }
        public override System.Data.ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        private string _parameterName = string.Empty;
        private string _sourceColumn = string.Empty;
        [AllowNull]
        public override string ParameterName { get => _parameterName; set => _parameterName = value ?? string.Empty; }
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get => _sourceColumn; set => _sourceColumn = value ?? string.Empty; }
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class RecordingParameterCollection : System.Data.Common.DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override System.Data.Common.DbParameter GetParameter(int index) => (System.Data.Common.DbParameter)_items[index];
        protected override System.Data.Common.DbParameter GetParameter(string parameterName) => throw new ArgumentOutOfRangeException(nameof(parameterName));
        protected override void SetParameter(int index, System.Data.Common.DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, System.Data.Common.DbParameter value) { }
    }
}
