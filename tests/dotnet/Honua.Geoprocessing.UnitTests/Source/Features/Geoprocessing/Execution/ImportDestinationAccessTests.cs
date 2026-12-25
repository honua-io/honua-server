// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ImportDestinationAccessTests
{
    [UnitTest]
    public void LayersReloadedBy_IncludesLayersOnTheTableAndOnEachOfItsGeometryViews()
    {
        var snapshot = HonuaLayerSinkExecutorTests.CatalogSnapshot(
            new HonuaLayerSinkExecutorTests.CatalogLayer(1, "etl.imported_parcels", MetadataV2StorageType.RelationalTable),
            new HonuaLayerSinkExecutorTests.CatalogLayer(2, "etl.imported_parcels__honua_pt", MetadataV2StorageType.RelationalTable),
            new HonuaLayerSinkExecutorTests.CatalogLayer(3, "etl.imported_parcels__honua_pg", MetadataV2StorageType.SqlView),
            new HonuaLayerSinkExecutorTests.CatalogLayer(4, "etl.imported_roads", MetadataV2StorageType.RelationalTable));

        ImportDestinationAccess.LayersReloadedBy(snapshot, Destination("etl", "parcels")).Select(static layer => layer.LayerId)
            .Should().BeEquivalentTo([1, 2, 3]);
    }

    [UnitTest]
    public void LayersReloadedBy_MatchesTheSchemaWithoutRegardToCase()
    {
        var snapshot = HonuaLayerSinkExecutorTests.CatalogSnapshot(new HonuaLayerSinkExecutorTests.CatalogLayer(7, "etl.imported_parcels", MetadataV2StorageType.RelationalTable));

        ImportDestinationAccess.LayersReloadedBy(snapshot, Destination("ETL", "parcels")).Select(static layer => layer.LayerId).Should().Equal(7);
    }

    [UnitTest]
    public void LayersReloadedBy_ReturnsEveryLayerOnTheSameTable()
    {
        var snapshot = HonuaLayerSinkExecutorTests.CatalogSnapshot(
            new HonuaLayerSinkExecutorTests.CatalogLayer(8, "etl.imported_parcels", MetadataV2StorageType.RelationalTable),
            new HonuaLayerSinkExecutorTests.CatalogLayer(9, "etl.imported_parcels", MetadataV2StorageType.RelationalTable));

        ImportDestinationAccess.LayersReloadedBy(snapshot, Destination("etl", "parcels")).Select(static layer => layer.LayerId).Should().BeEquivalentTo([8, 9]);
    }

    [UnitTest]
    public void LayersReloadedBy_IgnoresTheSameTableInAnotherSchema()
    {
        var snapshot = HonuaLayerSinkExecutorTests.CatalogSnapshot(new HonuaLayerSinkExecutorTests.CatalogLayer(5, "other.imported_parcels", MetadataV2StorageType.RelationalTable));

        ImportDestinationAccess.LayersReloadedBy(snapshot, Destination("etl", "parcels")).Should().BeEmpty();
    }

    private static ImportDestination Destination(string schema, string tableName) => new()
    {
        Services = new ServiceCollection().BuildServiceProvider(),
        Submitter = null,
        Schema = schema,
        TableName = tableName
    };
}
