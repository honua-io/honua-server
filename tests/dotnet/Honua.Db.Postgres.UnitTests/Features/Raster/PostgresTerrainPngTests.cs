// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
        executedSql[0].Should().Contain("ST_Transform(convex_hull, 3857)");
        executedSql[0].Should().NotContain("ST_Transform(tb.geom, srid)");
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
        executedSql[0].Should().Contain("ST_Transform(convex_hull, 4326)");
        executedSql[0].Should().NotContain("ST_Transform(tb.geom_4326, srid)");
    }

    private sealed class RecordingConnection(List<string> sql) : System.Data.Common.DbConnection
    {
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "test";
        public override string ServerVersion => "16";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
            => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new RecordingCommand(sql);
    }

    private sealed class RecordingCommand(List<string> sql) : System.Data.Common.DbCommand
    {
        private readonly System.Data.Common.DbParameterCollection _parameters = new RecordingParameterCollection();
        public override string CommandText { get; set; } = string.Empty;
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
            return new EmptyReader();
        }
    }

    private sealed class RecordingParameter : System.Data.Common.DbParameter
    {
        public override System.Data.DbType DbType { get; set; }
        public override System.Data.ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        public override string SourceColumn { get; set; } = string.Empty;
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
        protected override System.Data.Common.DbParameter GetParameter(string parameterName) => throw new IndexOutOfRangeException();
        protected override void SetParameter(int index, System.Data.Common.DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, System.Data.Common.DbParameter value) { }
    }

    private sealed class EmptyReader : System.Data.Common.DbDataReader
    {
        public override int FieldCount => 0;
        public override int Depth => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => false;
        public override bool NextResult() => false;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
    }
}
