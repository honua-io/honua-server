// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.MySql;
using Honua.Db.MySql.Features.FeatureStore;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.Db.MySql.Queries.Filters;
using NSubstitute;

namespace Honua.Db.MySql.Tests;

[Trait("Tier", "Fast")]
public sealed class MySqlMultiDbOracleSqlAuditTests
{
    private const int WebMercatorLayerId = 38570;

    [Theory]
    [InlineData(3857, 102100)]
    [InlineData(3857, 102113)]
    [InlineData(3857, 900913)]
    [InlineData(3857, 3785)]
    [InlineData(102100, 3857)]
    public void BuildSelectAndExtentQueries_WebMercatorOutputSridAlias_AreAccepted(int layerSrid, int requestedSrid)
    {
        var builder = CreateBuilder(layerSrid);
        var query = new FeatureQuery { OutputSrid = requestedSrid };

        var select = builder.BuildSelectQuery(WebMercatorLayerId, query);
        var extent = builder.BuildExtentQuery(WebMercatorLayerId, query);

        Assert.Contains("SELECT `id`", select.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM `parcels`", extent.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4326, 102100)]
    [InlineData(4326, 102113)]
    [InlineData(3857, 4326)]
    public void BuildSelectQuery_NonEquivalentOutputSrid_StillThrowsNotSupported(int layerSrid, int requestedSrid)
    {
        var builder = CreateBuilder(layerSrid);

        Assert.Throws<NotSupportedException>(
            () => builder.BuildSelectQuery(WebMercatorLayerId, new FeatureQuery { OutputSrid = requestedSrid }));
    }

    [Theory]
    [InlineData(3857, 102100)]
    [InlineData(3857, 102113)]
    [InlineData(3857, 900913)]
    [InlineData(3857, 3785)]
    [InlineData(102100, 3857)]
    public void BuildSelectQuery_WebMercatorSpatialFilterAlias_AcceptedAndBindsLayerSrid(int layerSrid, int filterSrid)
    {
        var mysqlBuilder = CreateBuilder(layerSrid, MySqlEngineFlavor.Mysql);
        var mariaBuilder = CreateBuilder(layerSrid, MySqlEngineFlavor.MariaDb);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(CreatePointWkb(0.0, 0.0), SpatialRelationship.Intersects, srid: filterSrid)
        };

        var mysqlSelect = mysqlBuilder.BuildSelectQuery(WebMercatorLayerId, query);
        var mariaSelect = mariaBuilder.BuildSelectQuery(WebMercatorLayerId, query);

        Assert.Contains($"ST_GeomFromWKB(@p0, {layerSrid}, 'axis-order=long-lat')", mysqlSelect.Sql, StringComparison.Ordinal);
        Assert.Contains($"ST_GeomFromWKB(@p0, {layerSrid})", mariaSelect.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4326, 102100)]
    [InlineData(3857, 4326)]
    public void BuildSelectQuery_NonEquivalentSpatialFilterSrid_StillThrowsNotSupported(int layerSrid, int filterSrid)
    {
        var builder = CreateBuilder(layerSrid);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(CreatePointWkb(0.0, 0.0), SpatialRelationship.Intersects, srid: filterSrid)
        };

        Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(WebMercatorLayerId, query));
    }

    [Theory]
    [InlineData("", "''")]
    [InlineData("alpha", "'alpha'")]
    [InlineData("O'Brien", "'O''Brien'")]
    public void MySqlSqlDialect_QuoteLiteral_WithoutBackslashes_UsesStandardSingleQuotedLiteral(
        string input,
        string expected)
    {
        Assert.Equal(expected, MySqlSqlDialect.Instance.QuoteLiteral(input));
    }

    [Theory]
    [InlineData("\\", "CHAR(92 USING utf8mb4)")]
    [InlineData("\\\\", "REPEAT(CHAR(92 USING utf8mb4), 2)")]
    [InlineData("a\\b", "CONCAT('a', CHAR(92 USING utf8mb4), 'b')")]
    [InlineData("C:\\Users\\O'Brien", "CONCAT('C:', CHAR(92 USING utf8mb4), 'Users', CHAR(92 USING utf8mb4), 'O''Brien')")]
    [InlineData("\\' OR 1=1 -- ", "CONCAT(CHAR(92 USING utf8mb4), ''' OR 1=1 -- ')")]
    public void MySqlSqlDialect_QuoteLiteral_WithBackslashes_IsIndependentOfNoBackslashEscapes(
        string input,
        string expected)
    {
        var sql = MySqlSqlDialect.Instance.QuoteLiteral(input);

        Assert.Equal(expected, sql);
        Assert.DoesNotContain("\\", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MySqlFeatureStore_QueryAsync_ZeroLimitWithRows_ReturnsTotalCountAndHasMoreWithoutSelect()
    {
        var dataAccess = Substitute.For<IFeatureDataAccess>();
        dataAccess.ExecuteCountQueryAsync(
                Arg.Any<ParameterizedQuery>(),
                Arg.Any<FeatureQuery>(),
                WebMercatorLayerId,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(5L));

        var store = new MySqlFeatureStore(
            CreateBuilder(3857),
            dataAccess,
            new LayerReadSecurityResolver(null, null, null, null));

        var result = await store.QueryAsync(WebMercatorLayerId, new FeatureQuery { Limit = 0 });

        Assert.Equal(5L, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.True(result.HasMoreResults);
        await dataAccess.DidNotReceive().ExecuteSelectQueryAsync(
            Arg.Any<ParameterizedQuery>(),
            Arg.Any<FeatureQuery>(),
            Arg.Any<int>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MySqlFeatureStore_QueryAsync_ZeroLimitAtOrPastEnd_ReturnsHasMoreFalse()
    {
        var dataAccess = Substitute.For<IFeatureDataAccess>();
        dataAccess.ExecuteCountQueryAsync(
                Arg.Any<ParameterizedQuery>(),
                Arg.Any<FeatureQuery>(),
                WebMercatorLayerId,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(5L));

        var store = new MySqlFeatureStore(
            CreateBuilder(3857),
            dataAccess,
            new LayerReadSecurityResolver(null, null, null, null));

        var result = await store.QueryAsync(WebMercatorLayerId, new FeatureQuery { Limit = 0, Offset = 5 });

        Assert.Equal(5L, result.TotalCount);
        Assert.Empty(result.Items);
        Assert.False(result.HasMoreResults);
    }

    private static MySqlFeatureQueryBuilder CreateBuilder(
        int srid,
        MySqlEngineFlavor flavor = MySqlEngineFlavor.Mysql)
        => new(new MySqlLayerMappingRegistry([
            new MySqlLayerMapping
            {
                LayerId = WebMercatorLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = srid,
                AttributeColumns = ["name"],
                GeometryType = GeometryType.Point
            }
        ]), flavor);

    private static byte[] CreatePointWkb(double x, double y)
    {
        var wkb = new byte[21];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13, 8), y);
        return wkb;
    }
}
