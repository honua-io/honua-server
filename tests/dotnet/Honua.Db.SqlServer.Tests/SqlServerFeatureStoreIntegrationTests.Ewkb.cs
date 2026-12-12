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
        var binding = CreateBinding(_provider, _tableName);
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
            EnforcedSqlFilter = new SqlServerFilterTranslator().Translate(expression, CreateBinding(_provider, _tableName).Resource)
        };
    }
}
