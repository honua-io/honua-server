// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_TriggerReturnsResultSet_ReportsOnlyAffectedRows()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"""
            CREATE TRIGGER [dbo].[{_tableName}_audit] ON [dbo].[{_tableName}]
            AFTER INSERT, UPDATE, DELETE AS SELECT CAST(1 AS bigint) AS audit_id
            """);

        var result = await FilteredWriter().ApplyEditsAsync(LayerId, FeatureEditBatch.Create(
            creates: [Row(4, "Alpha")], updates: [Row(3, "Alpha")], deletes: [99], rollbackOnFailure: false));

        Assert.Equal(4, Assert.Single(result.CreatedIds));
        Assert.Equal(3, Assert.Single(result.UpdateResults).ObjectId);
        Assert.False(Assert.Single(result.DeleteResults).IsSuccess);
        Assert.Equal(0, result.DeletedCount);
        Assert.NotNull(await _store.GetAsync(LayerId, 4));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_DistinctEmptyProjection_CountsOneTupleOnlyWhenRowsMatch()
    {
        var query = new FeatureQuery { Distinct = true, OutFields = [] };

        Assert.Equal(1, await _store.CountAsync(LayerId, query));
        Assert.Equal(0, await _store.CountAsync(LayerId, query with { Where = "objectid < 0" }));
        Assert.Single((await _store.QueryAsync(LayerId, query)).Items);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_UnpagedDistinct_RespectsDescendingOrderAndIncludesNullOnce()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"INSERT INTO [dbo].[{_tableName}] ([objectid]) VALUES (4), (5)");
        var query = new FeatureQuery { Distinct = true, OutFields = ["name"], OrderBy = [OrderByClause.Desc("name")] };

        var result = await _store.QueryAsync(LayerId, query);

        Assert.Equal(new string?[] { "Charlie", "Bravo", "Alpha", null }, result.Items.Select(row => (string?)row.Attributes["name"]));
        Assert.Equal(4, await _store.CountAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryObjectIdsAsync_ZeroLimit_ReturnsNoIds()
    {
        var query = new FeatureQuery { Limit = 0, Offset = 1 };
        Assert.Empty(await _store.QueryObjectIdsAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_RepeatedSortFieldAndTies_PagesFeaturesAndIdsConsistently()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [name] = NULL");
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Desc("name"), OrderByClause.Asc("NAME")],
            Limit = 1,
            Offset = 1
        };

        Assert.Equal(2, Assert.Single((await _store.QueryAsync(LayerId, query)).Items).Id);
        Assert.Equal(2, Assert.Single(await _store.QueryObjectIdsAsync(LayerId, query)));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task GetEstimatesAsync_NoGeometryColumn_ReturnsCountAndNullExtent()
    {
        var binding = CreateBinding(_provider, _tableName);
        var reader = _provider.CreateReaderForBinding(binding with
        {
            StorageMapping = binding.StorageMapping with { GeometryColumn = null }
        });

        var estimates = await reader.GetEstimatesAsync(LayerId);

        Assert.Equal(3, estimates.EstimatedCount);
        Assert.Null(estimates.Extent);
        Assert.Null(await reader.GetExtentAsync(LayerId));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task RollbackAsync_CancelledBeforeDispatch_CanRetryAndReleaseLocks()
    {
        await using var transaction = await FilteredWriter().BeginTransactionAsync();
        Assert.True((await transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(creates: [Row(4, "Alpha")]))).IsSuccess);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transaction.RollbackAsync(cancellation.Token));
        await transaction.RollbackAsync();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET LOCK_TIMEOUT 1000; SELECT COUNT(*) FROM [dbo].[{_tableName}] WITH (READCOMMITTEDLOCK) WHERE objectid = 4";
        Assert.Equal(0, await command.ExecuteScalarAsync());
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task SpatialFilter_IncludeNullGeometry_IncludesOnlyMatchingOrNullRowsWithinOtherFilters()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"""
            INSERT INTO [dbo].[{_tableName}] ([objectid], [name], [shape]) VALUES
              (4, 'Alpha', NULL), (5, 'Alpha', geometry::STGeomFromText('POINT EMPTY', 4326)), (6, 'Other', NULL)
            """);
        var point = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326).CreatePoint(new Coordinate(0, 0));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(new WKBWriter().Write(point), SpatialRelationship.Intersects, srid: 4326),
            IncludeNullGeometry = true,
            Where = "name IN ('Alpha', 'Bravo')",
            OrderBy = [OrderByClause.Asc("objectid")]
        };

        var features = await _store.QueryAsync(LayerId, query);

        Assert.Equal([1L, 4L], features.Items.Select(row => row.Id).ToArray());
        Assert.NotNull(features.Items[0].Geometry);
        Assert.Null(features.Items[1].Geometry);
        Assert.Equal(2, await _store.CountAsync(LayerId, query));
        var ids = await _store.QueryObjectIdsAsync(LayerId, query);
        Assert.Equal([1L, 4L], ids.ToArray());
        Assert.Equal(1, await _store.CountAsync(LayerId, query with { IncludeNullGeometry = false }));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task QueryAsync_ExcludeGeometry_FilterStillUsesSourceGeometry()
    {
        var point = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326).CreatePoint(new Coordinate(0, 0));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(new WKBWriter().Write(point), SpatialRelationship.Intersects, srid: 4326),
            ExcludeGeometry = true,
            OutputSrid = 3857
        };

        var feature = Assert.Single((await _store.QueryAsync(LayerId, query)).Items);

        Assert.Equal(1, feature.Id);
        Assert.Null(feature.Geometry);
        Assert.Equal("Alpha", feature.Attributes["name"]);
    }
}
