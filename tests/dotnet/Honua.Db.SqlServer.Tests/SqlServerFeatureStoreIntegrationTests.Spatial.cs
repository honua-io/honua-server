// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;
using NetTopologySuite.IO;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task EnvelopeIntersects_AntimeridianSplit_MatchesOnlyVisiblePointsInEitherHalf()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"""
            INSERT INTO [dbo].[{_tableName}] ([objectid], [name], [shape])
            VALUES
                (4, 'East', geometry::Point(175, 0, 4326)),
                (5, 'West', geometry::Point(-175, 0, 4326)),
                (6, 'Hidden', geometry::Point(-175, 0, 4326))
            """);
        var halves = new WKTReader().Read(
            "MULTIPOLYGON (((170 -1,180 -1,180 1,170 1,170 -1)),((-180 -1,-170 -1,-170 1,-180 1,-180 -1)))");
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(new WKBWriter().Write(halves), SpatialRelationship.EnvelopeIntersects, srid: 4326)
                with { AntimeridianSplit = true },
            OrderBy = [OrderByClause.Asc("objectid")]
        };
        var reader = FilteredReader("objectid < 6");

        Assert.Equal(new long[] { 4, 5 }, (await reader.QueryAsync(LayerId, query)).Items.Select(feature => feature.Id));
        Assert.Equal(new long[] { 4, 5 }, await reader.QueryObjectIdsAsync(LayerId, query));
        Assert.Equal(2, await reader.CountAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ReadGeometry_DifferentAdvertisedSrid_RequiresExplicitStorageOutput()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [shape].STSrid = 3857");
        var reader = _provider.CreateReaderForBinding(CreateBinding(_provider, srids: new(3857)));
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [Actual Name] nvarchar(100) NULL");
        var aliased = _provider.CreateReaderForBinding(CreateBinding(_provider, "Actual Name", srids: new(3857)));
        await Assert.ThrowsAsync<NotSupportedException>(() => aliased.GetAsync(LayerId, 2));

        await Assert.ThrowsAsync<NotSupportedException>(() => reader.GetAsync(LayerId, 2));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryAsync(LayerId, new FeatureQuery()));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.GetExtentAsync(LayerId));
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.GetEstimatesAsync(LayerId));

        var native = new FeatureQuery { OutputSrid = 3857, SpatialReferenceSrid = 4326 };
        var features = await reader.QueryAsync(LayerId, native);
        Assert.Equal(3, features.Items.Length);
        var point = new WKBReader().Read(features.Items.Single(feature => feature.Id == 2).Geometry!);
        Assert.Equal(10d, point.Coordinate.X);
        Assert.Equal(20d, point.Coordinate.Y);
        var attributes = await reader.QueryAsync(LayerId, new FeatureQuery { ExcludeGeometry = true });
        Assert.Equal(3, attributes.Items.Length);
        Assert.All(attributes.Items, feature => Assert.Null(feature.Geometry));
        Assert.Equal(3857, (await reader.GetExtentAsync(LayerId, native))!.Value.SpatialReference);
        Assert.Equal(3, await reader.CountAsync(LayerId, new FeatureQuery()));
        Assert.Equal(3, (await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery())).Length);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_DifferentAdvertisedSrid_DoesNotRelabelGeometry()
    {
        var writer = FilteredWriter(edit: new(Srids: new(3857)));
        var point = new WKBWriter().Write(new WKTReader().Read("POINT (10 20)"));
        var edit = Row(4, "Alpha") with { Geometry = point };
        var batch = FeatureEditBatch.Create(creates: [edit, Row(5, "Charlie")]);
        var result = await writer.ApplyEditsAsync(LayerId, batch);

        Assert.Equal([false, true], result.CreateResults.Select(row => row.IsSuccess).ToArray());
        Assert.Null(await _store.GetAsync(LayerId, 4));
        Assert.Null((await _store.GetAsync(LayerId, 5))!.Value.Geometry);
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_MismatchedEwkbSrid_RollsBackEarlierChanges()
    {
        var writer = FilteredWriter();
        var point = new WKTReader().Read("POINT (10 20)");
        point.SRID = 3857;
        var wkb = new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(point);
        var batch = FeatureEditBatch.Create(operations:
        [
            FeatureEditOperation.Create(Row(4, "Alpha")),
            FeatureEditOperation.Update(Row(1, "Charlie") with { Geometry = wkb })
        ], rollbackOnFailure: true);

        var result = await writer.ApplyEditsAsync(LayerId, batch);

        Assert.True(result.WasRolledBack);
        Assert.Null(await _store.GetAsync(LayerId, 4));
        Assert.Equal("Alpha", (await _store.GetAsync(LayerId, 1))!.Value.Attributes["name"]);
    }
}
