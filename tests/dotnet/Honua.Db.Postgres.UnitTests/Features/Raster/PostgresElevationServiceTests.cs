// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresElevationServiceTests
{
    [Fact]
    public async Task QueryPointAsync_WhenPixelHasDataIsFalse_PreservesNullElevationDespiteBandValue()
    {
        var service = CreatePointService(new PixelValueResult
        {
            X = 10.0,
            Y = 20.0,
            Srid = 4326,
            HasData = false,
            BandValues = new Dictionary<int, object?> { [1] = -9999.0, [2] = 123.45 }
        });

        var result = await service.QueryPointAsync(1, 10.0, 20.0, 4326, RasterMergeStrategy.Newest);

        result.Elevation.Should().BeNull();
        result.NoData.Should().BeTrue();
        result.OutOfBounds.Should().BeFalse();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task QueryPointAsync_WhenBandValueIsNonFinite_TreatsAsNoData(double nonFiniteValue)
    {
        var service = CreatePointService(new PixelValueResult
        {
            X = 10.0,
            Y = 20.0,
            Srid = 4326,
            HasData = true,
            BandValues = new Dictionary<int, object?> { [1] = nonFiniteValue }
        });

        var result = await service.QueryPointAsync(1, 10.0, 20.0, 4326, RasterMergeStrategy.Newest);

        result.Elevation.Should().BeNull();
        result.NoData.Should().BeTrue();
        result.OutOfBounds.Should().BeFalse();
    }

    private static PostgresElevationService CreatePointService(PixelValueResult pixel)
    {
        var sampleRaster = new RasterInfo
        {
            Id = 42,
            LayerId = 1,
            Name = "dem",
            Width = 10,
            Height = 10,
            BandCount = 2,
            Srid = 4326,
            PixelType = "32BF",
            NoDataValue = -9999
        };
        var store = Substitute.For<IRasterStore>();
        store.ListRastersAsync(1, Arg.Any<CancellationToken>()).Returns([sampleRaster]);
        store.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([sampleRaster]);
        store.IdentifyMosaicAsync(
                1,
                Arg.Any<long[]>(),
                RasterMergeStrategy.Newest,
                10.0,
                20.0,
                4326,
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(),
                Arg.Any<CancellationToken>())
            .Returns(pixel);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        crsRegistry.ResolveBySridAsync(4326, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition("EPSG:4326", 4326, AxisOrder.EastNorth, true));
        return new PostgresElevationService(
            Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            crsRegistry,
            store,
            NullLogger<PostgresElevationService>.Instance);
    }

    [UnitTest]
    public void BuildProfileSql_WindowsBlocksToPerRasterSampleExtentInsteadOfUnboundedUnion()
    {
        var service = new PostgresElevationService(
            Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            Substitute.For<ICrsRegistry>(),
            Substitute.For<IRasterStore>(),
            NullLogger<PostgresElevationService>.Instance);

        var sql = service.BuildProfileSql(RasterMergeStrategy.Newest);

        sql.Should().Contain("raster_srids AS MATERIALIZED");
        sql.Should().Contain("SELECT DISTINCT rd.srid");
        sql.Should().Contain("ON p.srid = rd.srid");
        sql.Should().NotContain("LIMIT 1");
        sql.Should().Contain("sample_bounds AS MATERIALIZED");
        sql.Should().Contain("sample_extent.geom");
        sql.Should().Contain("b.extent &&");
        sql.Should().NotContain("WHERE b.raster_data_id = rd.id AND b.overview_factor = 1)");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task QueryProfileAsync_WhenPostgisReturnsNonFiniteElevation_TreatsSampleAsNoData(double nonFiniteValue)
    {
        var service = CreateProfileStubService(
            (0, 0.0, 100.0, nonFiniteValue),
            (1, 100.0, 100.0, nonFiniteValue));

        var result = await service.QueryProfileAsync(
            layerId: 1,
            lineWkb: new byte[41],
            lineSrid: 4326,
            options: new ProfileSamplingOptions { SampleCount = 2, DefaultSampleCount = 2, MaxSampleCount = 10 },
            mergeStrategy: RasterMergeStrategy.Newest);

        result.IsAllNoData.Should().BeTrue();
        result.Samples.Should().OnlyContain(static s => s.NoData && s.Elevation == null);
    }

    private static PostgresElevationService CreateProfileStubService(
        params (int Idx, double Dist, double Length, double Elev)[] rows)
    {
        var sampleRaster = new RasterInfo
        {
            Id = 42,
            LayerId = 1,
            Name = "dem",
            Width = 10,
            Height = 10,
            BandCount = 1,
            Srid = 4326,
            PixelType = "32BF"
        };
        var store = Substitute.For<IRasterStore>();
        store.ListRastersAsync(1, Arg.Any<CancellationToken>()).Returns([sampleRaster]);
        store.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([sampleRaster]);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connectionProvider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(new StubDbConnection(rows));
        return new PostgresElevationService(
            connectionProvider,
            crsRegistry,
            store,
            NullLogger<PostgresElevationService>.Instance);
    }

    private sealed class StubDbConnection(IReadOnlyList<(int Idx, double Dist, double Length, double Elev)> rows)
        : System.Data.Common.DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database { get; } = "stub";
        public override string DataSource { get; } = "stub";
        public override string ServerVersion => "1.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
            => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new StubDbCommand(rows);
    }

    private sealed class StubDbCommand(IReadOnlyList<(int Idx, double Dist, double Length, double Elev)> rows)
        : System.Data.Common.DbCommand
    {
        private readonly StubParameterCollection _parameters = new();
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override System.Data.CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
        protected override System.Data.Common.DbConnection? DbConnection { get; set; }
        protected override System.Data.Common.DbParameterCollection DbParameterCollection => _parameters;
        protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override System.Data.Common.DbParameter CreateDbParameter() => new StubDbParameter();
        protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
        {
            var table = new System.Data.DataTable();
            table.Columns.Add("idx", typeof(int));
            table.Columns.Add("dist_m", typeof(double));
            table.Columns.Add("line_length_m", typeof(double));
            table.Columns.Add("elev", typeof(double));
            foreach (var row in rows)
            {
                table.Rows.Add(row.Idx, row.Dist, row.Length, row.Elev);
            }

            return table.CreateDataReader();
        }
    }

    private sealed class StubDbParameter : System.Data.Common.DbParameter
    {
        public override System.Data.DbType DbType { get; set; }
        public override System.Data.ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class StubParameterCollection : System.Data.Common.DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => throw new NotSupportedException();
        protected override System.Data.Common.DbParameter GetParameter(int index) => (System.Data.Common.DbParameter)_items[index];
        protected override System.Data.Common.DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, System.Data.Common.DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, System.Data.Common.DbParameter value) => throw new NotSupportedException();
    }

    [Fact]
    public void IsRasterAlignmentFailure_ExactPostgisInvariant_ReturnsTrue()
    {
        var exception = CreateInternalError(
            "rt_raster_from_two_rasters: The two rasters provided do not have the same alignment",
            "rt_raster_from_two_rasters");

        PostgresElevationService.IsRasterAlignmentFailure(exception).Should().BeTrue();
    }

    [Fact]
    public void IsRasterAlignmentFailure_UnrelatedInternalErrorFromSameRoutine_ReturnsFalse()
    {
        var exception = CreateInternalError(
            "rt_raster_from_two_rasters: raster dimensions are invalid",
            "rt_raster_from_two_rasters");

        PostgresElevationService.IsRasterAlignmentFailure(exception).Should().BeFalse();
    }

    [UnitTest]
    public void ResolveSourceMetadata_SinglePass_ComputesUniformAndConflictingFields()
    {
        var rasters = new[]
        {
            new RasterInfo { Id = 1, LayerId = 1, Name = "a", Width = 1, Height = 1, BandCount = 1, Srid = 4326, PixelType = "32BF", NoDataValue = -9999 },
            new RasterInfo { Id = 2, LayerId = 1, Name = "b", Width = 1, Height = 1, BandCount = 1, Srid = 4326, PixelType = "32bf", NoDataValue = -9999 }
        };

        var uniform = PostgresElevationService.ResolveSourceMetadata(rasters);
        uniform.SourceSrid.Should().Be(4326);
        uniform.PixelType.Should().Be("32BF");
        uniform.NoDataValue.Should().Be(-9999);

        var mixed = PostgresElevationService.ResolveSourceMetadata(
        [
            rasters[0],
            new RasterInfo { Id = 3, LayerId = 1, Name = "c", Width = 1, Height = 1, BandCount = 1, Srid = 3857, PixelType = "16BSI", NoDataValue = -1 }
        ]);
        mixed.SourceSrid.Should().BeNull();
        mixed.PixelType.Should().BeNull();
        mixed.NoDataValue.Should().BeNull();
    }

    [UnitTest]
    public void RasterMetadataHelpers_ResolveSingleValue_ReturnsSingleOrNull()
    {
        RasterMetadataHelpers.ResolveSingleValue<int>([null, 4326, 4326]).Should().Be(4326);
        RasterMetadataHelpers.ResolveSingleValue<int>([4326, 3857]).Should().BeNull();
        RasterMetadataHelpers.ResolveSingleString([null, "32BF", "32bf"]).Should().Be("32BF");
        RasterMetadataHelpers.ResolveSingleString(["32BF", "16BSI"]).Should().BeNull();
    }

    [UnitTest]
    public void BuildIntersectingRasterIdsSql_AppliesLimitPlusOneAndDefaults()
    {
        var sql = PostgresElevationService.BuildIntersectingRasterIdsSql("public.raster_data");

        sql.Should().Contain("LIMIT @maxRastersPlusOne");
        PostgresElevationService.DefaultMaxIntersectingRasters.Should().Be(1_000);
        PostgresElevationService.DefaultQueryCommandTimeoutSeconds.Should().Be(30);
    }

    [UnitTest]
    public async Task QueryPointAsync_WhenStoreMatchesExceedLimit_ThrowsInvalidGeometry()
    {
        var r1 = new RasterInfo { Id = 1, LayerId = 1, Name = "a", Width = 10, Height = 10, BandCount = 1, Srid = 4326, PixelType = "32BF" };
        var r2 = new RasterInfo { Id = 2, LayerId = 1, Name = "b", Width = 10, Height = 10, BandCount = 1, Srid = 4326, PixelType = "32BF" };
        var store = Substitute.For<IRasterStore>();
        store.ListRastersAsync(1, Arg.Any<CancellationToken>()).Returns([r1, r2]);
        store.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([r1, r2]);
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        crsRegistry.ResolveBySridAsync(4326, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition("EPSG:4326", 4326, AxisOrder.EastNorth, true));
        var service = new PostgresElevationService(
            Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            crsRegistry,
            store,
            NullLogger<PostgresElevationService>.Instance)
        {
            MaxIntersectingRasters = 1
        };

        var act = () => service.QueryPointAsync(layerId: 1, x: 10.0, y: 20.0, srid: 4326, mergeStrategy: RasterMergeStrategy.Newest);

        var ex = await act.Should().ThrowAsync<ElevationQueryException>();
        ex.Which.FailureKind.Should().Be(ElevationFailureKind.InvalidGeometry);
        ex.Which.Message.Should().Contain("more than 1 rasters");
    }

    private static PostgresException CreateInternalError(string message, string? routine)
        => new(
            messageText: message,
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.InternalError,
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: null,
            tableName: null,
            columnName: null,
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: routine);
}
