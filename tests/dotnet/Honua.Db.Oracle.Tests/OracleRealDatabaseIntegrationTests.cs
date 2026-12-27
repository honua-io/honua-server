// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;
using Xunit;

namespace Honua.Db.Oracle.Tests;

[Trait("Category", "Oracle")]
public sealed class OracleRealDatabaseIntegrationTests : IClassFixture<OracleRealDatabaseFixture>
{
    private readonly OracleRealDatabaseFixture _fixture;

    public OracleRealDatabaseIntegrationTests(OracleRealDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [RequiredOracleEnvironmentFact]
    public async Task Connection_OpensAgainstRealOracleFree()
    {
        await using var connection = new OracleConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [RequiredOracleEnvironmentFact]
    public async Task QueryBuildAndExecute_AgainstRealTable_ReturnsSeededRows()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), ["NAME", "AREA"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME", "AREA"], dataConnection: null, CancellationToken.None);

        Assert.Equal(5, features.Length);
        Assert.All(features, f => Assert.NotNull(f.Geometry));
    }

    [RequiredOracleEnvironmentFact]
    public async Task QueryBuildAndExecute_WithWhereClause_ReturnsFilteredRow()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { Where = "name = 'Parcel 3'" },
            ["NAME", "AREA"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME", "AREA"], dataConnection: null, CancellationToken.None);

        var feature = Assert.Single(features);
        Assert.Equal(3, feature.Id);
    }

    [RequiredOracleEnvironmentFact]
    public async Task CountAsync_AgainstRealTable_ReturnsRowCount()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var countQuery = OracleFeatureQueryBuilder.BuildCountQuery(mapping, new FeatureQuery());
        var count = await dataAccess.ExecuteCountAsync(mapping, countQuery, dataConnection: null, CancellationToken.None);

        Assert.Equal(5, count);
    }

    [RequiredOracleEnvironmentFact]
    public async Task WkbDecode_AgainstRealSdoGeometry_RoundTripsCoordinates()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { Where = "name = 'Parcel 1'" },
            ["NAME"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME"], dataConnection: null, CancellationToken.None);

        var feature = Assert.Single(features);
        Assert.NotNull(feature.Geometry);

        var reader = new WKBReader();
        var geometry = reader.Read(feature.Geometry);

        var point = Assert.IsType<Point>(geometry);
        Assert.Equal(-121.99, point.X, precision: 6);
        Assert.Equal(37.01, point.Y, precision: 6);
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteSelectAsync_NumberBeyondDecimalPrecision_ReturnsRoundedValue()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { Where = "name = 'Parcel 1'" },
            ["NAME", "RATIO"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME", "RATIO"], dataConnection: null, CancellationToken.None);

        var feature = Assert.Single(features);
        Assert.Equal(1d / 3, Convert.ToDouble(feature.Attributes["RATIO"], System.Globalization.CultureInfo.InvariantCulture), precision: 12);
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteSelectAsync_DistinctValues_ReturnsEachValueOnce()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { Distinct = true, OutFields = ["NAME"] },
            ["NAME", "AREA"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME"], dataConnection: null, CancellationToken.None);

        Assert.Equal(5, features.Length);
        Assert.All(features, feature => Assert.Null(feature.Geometry));
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialFilter_Intersects_ReturnsMatchingRows()
    {
        var features = await QueryWithBoxAsync(SpatialRelationship.Intersects);

        Assert.Equal([2L, 3L, 4L], features.Select(f => f.Id).Order());
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialFilter_EnvelopeIntersects_ReturnsMatchingRows()
    {
        var features = await QueryWithBoxAsync(SpatialRelationship.EnvelopeIntersects);

        Assert.Equal([2L, 3L, 4L], features.Select(f => f.Id).Order());
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialFilter_Disjoint_ExcludesMatchingRows()
    {
        var features = await QueryWithBoxAsync(SpatialRelationship.Disjoint);

        Assert.Equal([1L, 5L], features.Select(f => f.Id).Order());
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialFilter_Contains_ReturnsRowsInsideFilterPolygon()
    {
        var features = await QueryWithBoxAsync(SpatialRelationship.Contains);

        Assert.Equal([2L, 3L, 4L], features.Select(f => f.Id).Order());
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteExtentAsync_AgainstRealTable_ReturnsExpectedBoundsAndSrid()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query: null, ["NAME"]);
        var extent = await dataAccess.ExecuteExtentAsync(mapping, query, dataConnection: null, CancellationToken.None);

        Assert.NotNull(extent);
        Assert.Equal(4326, extent!.Value.SpatialReference);
        Assert.Equal(-121.99, extent.Value.MinX, precision: 6);
        Assert.Equal(37.01, extent.Value.MinY, precision: 6);
        Assert.Equal(-121.95, extent.Value.MaxX, precision: 6);
        Assert.Equal(37.05, extent.Value.MaxY, precision: 6);
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteExtentAsync_WithWhereClause_ReturnsFilteredBounds()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildExtentQuery(
            mapping,
            new FeatureQuery { Where = "objectid >= 2 AND objectid <= 4" },
            ["NAME"]);
        var extent = await dataAccess.ExecuteExtentAsync(mapping, query, dataConnection: null, CancellationToken.None);

        Assert.NotNull(extent);
        Assert.Equal(-121.98, extent!.Value.MinX, precision: 6);
        Assert.Equal(37.02, extent.Value.MinY, precision: 6);
        Assert.Equal(-121.96, extent.Value.MaxX, precision: 6);
        Assert.Equal(37.04, extent.Value.MaxY, precision: 6);
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteSelectAsync_OrderByDescWithOffsetAndLimit_ReturnsExpectedPage()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery
            {
                OrderBy = [new OrderByClause("OBJECTID", ascending: false)],
                Offset = 1,
                Limit = 2
            },
            ["NAME"]);
        var features = await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME"], dataConnection: null, CancellationToken.None);

        Assert.Equal([4L, 3L], features.Select(f => f.Id));
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteObjectIdsAsync_WithWhereClause_ReturnsMatchingIdsOrdered()
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();

        var query = OracleFeatureQueryBuilder.BuildObjectIdsQuery(
            mapping,
            new FeatureQuery
            {
                Where = "area >= 300",
                OrderBy = [new OrderByClause("OBJECTID", ascending: true)]
            },
            ["NAME", "AREA"]);
        var ids = await dataAccess.ExecuteObjectIdsAsync(mapping, query, dataConnection: null, CancellationToken.None);

        Assert.Equal([3L, 4L, 5L], ids.ToArray());
    }

    [RequiredOracleEnvironmentFact]
    public async Task ExecuteSelectAsync_MissingTable_WrapsDbExceptionWithoutLeakingSql()
    {
        var missingMapping = OracleRealDatabaseFixture.BuildMapping(layerId: 42, tableName: "HONUA_DOES_NOT_EXIST");
        var dataAccess = _fixture.CreateDataAccess();
        var query = OracleFeatureQueryBuilder.BuildSelectQuery(missingMapping, new FeatureQuery(), []);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dataAccess.ExecuteSelectAsync(missingMapping, query, [], dataConnection: null, CancellationToken.None));

        Assert.Equal("Oracle select query failed for layer 42.", ex.Message);
        Assert.DoesNotContain("HONUA_DOES_NOT_EXIST", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<OracleException>(ex.InnerException);
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialGuard_StandardSdoGeometryTable_Succeeds()
    {
        var guard = _fixture.CreateSpatialGuard();
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();

        var exception = await Record.ExceptionAsync(() =>
            guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, CancellationToken.None));

        Assert.Null(exception);
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialGuard_NonSdoGeometryColumn_ThrowsNotSupportedException()
    {
        var guard = _fixture.CreateSpatialGuard();
        var mapping = OracleRealDatabaseFixture.BuildMapping(layerId: 2, tableName: OracleRealDatabaseFixture.NonSdoTableName);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, CancellationToken.None));

        Assert.Contains("SDO_GEOMETRY", ex.Message, StringComparison.Ordinal);
    }

    [RequiredOracleEnvironmentFact]
    public async Task SpatialGuard_ArcSdeVersionedTable_ThrowsNotSupportedException()
    {
        var guard = _fixture.CreateSpatialGuard();
        var mapping = OracleRealDatabaseFixture.BuildMapping(layerId: 3, tableName: OracleRealDatabaseFixture.VersionedTableName);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, CancellationToken.None));

        Assert.Contains("SDE_STATE_ID", ex.Message, StringComparison.Ordinal);
    }

    private async Task<IReadOnlyList<Feature>> QueryWithBoxAsync(SpatialRelationship relationship)
    {
        var mapping = OracleRealDatabaseFixture.BuildParcelsMapping();
        var dataAccess = _fixture.CreateDataAccess();
        var boxWkb = CreateBoxPolygonWkb(new BoxBounds { MinX = -121.985, MinY = 37.015, MaxX = -121.955, MaxY = 37.045 });

        var query = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery
            {
                SpatialFilter = SpatialFilter.Create(boxWkb, relationship, srid: 4326)
            },
            ["NAME"]);
        return await dataAccess.ExecuteSelectAsync(mapping, query, ["NAME"], dataConnection: null, CancellationToken.None);
    }

    private readonly record struct BoxBounds
    {
        public required double MinX { get; init; }
        public required double MinY { get; init; }
        public required double MaxX { get; init; }
        public required double MaxY { get; init; }
    }

    private static byte[] CreateBoxPolygonWkb(BoxBounds box)
    {
        var coords = new[]
        {
            new Coordinate(box.MinX, box.MinY),
            new Coordinate(box.MaxX, box.MinY),
            new Coordinate(box.MaxX, box.MaxY),
            new Coordinate(box.MinX, box.MaxY),
            new Coordinate(box.MinX, box.MinY)
        };
        var polygon = GeometryFactory.Default.CreatePolygon(coords);
        return new WKBWriter().Write(polygon);
    }
}

public sealed class OracleRealDatabaseFixture : IAsyncLifetime
{
    public const string TestOracleEnvVar = "HONUA_TEST_ORACLE";
    public const string ParcelsTableName = "HONUA_SMOKE_PARCELS";
    public const string NonSdoTableName = "HONUA_SMOKE_NONSDO";
    public const string VersionedTableName = "HONUA_SMOKE_VERSIONED";
    private const int DefaultLayerId = 1;

    private OracleContainer? _container;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!ShouldRun)
        {
            return;
        }

        _container = new OracleBuilder()
            // NOT the "slim" variant: gvenzl/oracle-free's slim images strip out Oracle Spatial
            // (SDO_GEOMETRY raises ORA-00902: invalid datatype).
            .WithImage("gvenzl/oracle-free:23-faststart")
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        ConnectionString = _container.GetConnectionString();

        await using var connection = new OracleConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await SeedParcelsTableAsync(connection).ConfigureAwait(false);
        await SeedGuardTablesAsync(connection).ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static OracleLayerMapping BuildParcelsMapping()
        => BuildMapping(DefaultLayerId, ParcelsTableName);

    internal static OracleLayerMapping BuildMapping(int layerId, string tableName)
    {
        var storage = new LayerStorageMapping(
            TableName: tableName,
            SchemaName: null,
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: 4326);

        return OracleLayerMapping.FromStorage(layerId, storage);
    }

    internal OracleFeatureDataAccess CreateDataAccess()
        => new(
            new RealOracleConnectionFactory(ConnectionString),
            Options.Create(new OracleOptions()),
            NullLogger<OracleFeatureDataAccess>.Instance);

    internal OracleSpatialGuard CreateSpatialGuard()
        => new(
            new OracleSpatialMetadataProbe(new RealOracleConnectionFactory(ConnectionString)),
            NullLogger<OracleSpatialGuard>.Instance);

    private static bool ShouldRun
        => string.Equals(Environment.GetEnvironmentVariable(TestOracleEnvVar), "1", StringComparison.Ordinal);

    private static async Task SeedParcelsTableAsync(OracleConnection connection)
    {
        await ExecuteAsync(connection, $"""
            CREATE TABLE {ParcelsTableName} (
                objectid NUMBER(19) NOT NULL PRIMARY KEY,
                shape SDO_GEOMETRY,
                name VARCHAR2(64),
                area NUMBER,
                ratio NUMBER
            )
            """).ConfigureAwait(false);

        for (var i = 1; i <= 5; i++)
        {
            var lon = -122.0 + (i * 0.01);
            var lat = 37.0 + (i * 0.01);
            await ExecuteAsync(connection, FormattableString.Invariant($"""
                INSERT INTO {ParcelsTableName} (objectid, shape, name, area, ratio)
                VALUES ({i}, SDO_GEOMETRY(2001, 4326, SDO_POINT_TYPE({lon}, {lat}, NULL), NULL, NULL), 'Parcel {i}', {i * 100.5}, {i} / 3)
                """)).ConfigureAwait(false);
        }

        await CreateParcelsSpatialIndexAsync(connection).ConfigureAwait(false);
        await ExecuteAsync(connection, "COMMIT").ConfigureAwait(false);
    }

    private static async Task CreateParcelsSpatialIndexAsync(OracleConnection connection)
    {
        await ExecuteAsync(connection, $"""
            INSERT INTO USER_SDO_GEOM_METADATA (TABLE_NAME, COLUMN_NAME, DIMINFO, SRID)
            VALUES (
                '{ParcelsTableName}',
                'SHAPE',
                SDO_DIM_ARRAY(
                    SDO_DIM_ELEMENT('X', -180, 180, 0.005),
                    SDO_DIM_ELEMENT('Y', -90, 90, 0.005)
                ),
                4326
            )
            """).ConfigureAwait(false);

        await ExecuteAsync(connection,
            $"CREATE INDEX IDX_HONUA_SMOKE_PARCELS_SHAPE ON {ParcelsTableName}(shape) INDEXTYPE IS MDSYS.SPATIAL_INDEX")
            .ConfigureAwait(false);
    }

    private static async Task SeedGuardTablesAsync(OracleConnection connection)
    {
        await ExecuteAsync(connection, $"""
            CREATE TABLE {NonSdoTableName} (
                objectid NUMBER(19) NOT NULL PRIMARY KEY,
                shape BLOB
            )
            """).ConfigureAwait(false);

        await ExecuteAsync(connection, $"""
            CREATE TABLE {VersionedTableName} (
                objectid NUMBER(19) NOT NULL PRIMARY KEY,
                shape SDO_GEOMETRY,
                sde_state_id NUMBER(19)
            )
            """).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(OracleConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private sealed class RealOracleConnectionFactory(string connectionString) : IOracleConnectionFactory
    {
        public async Task<OracleConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            var connection = new OracleConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequiredOracleEnvironmentFactAttribute : FactAttribute
{
    public RequiredOracleEnvironmentFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OracleRealDatabaseFixture.TestOracleEnvVar), "1", StringComparison.Ordinal))
        {
            Skip = "Set HONUA_TEST_ORACLE=1 (Docker required) to run the real-Oracle integration lane.";
        }
    }
}
