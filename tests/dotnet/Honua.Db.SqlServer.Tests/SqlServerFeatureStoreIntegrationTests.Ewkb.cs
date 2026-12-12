// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.Db.SqlServer.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Data.SqlClient;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.SqlServer.Tests;

public sealed partial class SqlServerFeatureStoreIntegrationTests
{
    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_PointZmFilter_IntersectsGeometryInTwoDimensions()
    {
        var ewkb = PointEwkb(4326);
        Assert.Equal(1, await _store.CountAsync(LayerId, DirectIntersects(ewkb)));
        Assert.Equal(1, await _store.CountAsync(LayerId, TranslatedIntersects(ewkb)));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_PointZmFilter_IntersectsGeographyInTwoDimensions()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"ALTER TABLE [dbo].[{_tableName}] ADD [earth] geography NULL");
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [earth] = geography::STGeomFromText([shape].STAsText(), 4326)");
        var binding = CreateBinding(_provider);
        var store = _provider.CreateReaderForBinding(binding with
        {
            StorageMapping = binding.StorageMapping with
            {
                GeometryColumn = "earth",
                ProviderOptions = new Dictionary<string, string> { [SqlServerProviderOptions.GeometryType] = "geography" }
            }
        });

        var ewkb = PointEwkb(4326);
        Assert.Equal(1, await store.CountAsync(LayerId, DirectIntersects(ewkb)));
        Assert.Equal(1, await store.CountAsync(LayerId, TranslatedIntersects(ewkb)));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_MismatchedEmbeddedSrid_RejectsDirectAndTranslatedFilters()
    {
        var ewkb = PointEwkb(3857, includeZm: false);
        await Assert.ThrowsAsync<NotSupportedException>(() => _store.CountAsync(LayerId, DirectIntersects(ewkb)));
        await Assert.ThrowsAsync<NotSupportedException>(() => _store.CountAsync(LayerId, TranslatedIntersects(ewkb)));
    }

    private static byte[] PointEwkb(int srid, bool includeZm = true)
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid: srid);
        var point = factory.CreatePoint(new CoordinateZM(0, 0, 3, 4));
        return new WKBWriter(ByteOrder.LittleEndian, handleSRID: true, emitZ: includeZm, emitM: includeZm).Write(point);
    }

    private static FeatureQuery DirectIntersects(byte[] ewkb) => new()
    {
        SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: null)
    };

    private FeatureQuery TranslatedIntersects(byte[] ewkb)
    {
        var expression = new SpatialPredicate(
            SpatialOperator.Intersects, new PropertyReference("shape"), new GeometryLiteral(ewkb, 0, "WKB"));
        return new FeatureQuery
        {
            EnforcedSqlFilter = new SqlServerFilterTranslator().Translate(expression, CreateBinding(_provider).Resource)
        };
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_WebMercatorAlias_UsesStorageSridForDirectFilter()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [shape].STSrid = 3857");
        var reader = _provider.CreateReaderForBinding(CreateBinding(_provider, srids: new(3857, 102100)));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(PointEwkb(102100), SpatialRelationship.Intersects, srid: 102100)
        };
        Assert.Equal(1, await reader.CountAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task CountAsync_WebMercatorAlias_UsesStorageSridForTranslatedLiteral()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await Execute(connection, $"UPDATE [dbo].[{_tableName}] SET [shape].STSrid = 3857");
        var binding = CreateBinding(_provider, srids: new(3857, 102100));
        var reader = _provider.CreateReaderForBinding(binding);
        var expression = new SpatialPredicate(SpatialOperator.Intersects,
            new PropertyReference("shape"), new GeometryLiteral(PointEwkb(102100), 102100, "WKB"));
        var query = new FeatureQuery
        {
            EnforcedSqlFilter = new SqlServerFilterTranslator().Translate(expression, binding.Resource)
        };
        Assert.Equal(1, await reader.CountAsync(LayerId, query));
    }

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: "missing-credential:HONUA_SQLSERVER_TEST_CONNECTION")]
    public async Task ApplyEditsAsync_WebMercatorAlias_WritesStorageSrid()
    {
        var writer = FilteredWriter(edit: new(Srids: new(3857, 102100)));
        var edit = Row(4, "Alpha") with { Geometry = PointEwkb(102100, includeZm: false) };
        var result = await writer.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(creates: [edit]));
        Assert.True(result.IsSuccess);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT [shape].STSrid FROM [dbo].[{_tableName}] WHERE [objectid] = 4";
        Assert.Equal(3857, await command.ExecuteScalarAsync());
    }
}
