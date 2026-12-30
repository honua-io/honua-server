// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Metadata;

public sealed partial class PostgresMetadataV2GraphStoreCompatFallbackTests
{
    [IntegrationTest]
    public async Task GetCurrentAsync_NonFeaturesAndExternalFeaturesLayers_PopulatePhysicalOptionsWithoutManagedColumns()
    {
        var snapshot = await LoadCompatSnapshotAsync(schema => $$"""
            INSERT INTO "{{schema}}".layers (
                layer_id, layer_name, description, table_schema, table_name,
                primary_key_column, geometry_column, storage_srid, geometry_type, srid
            )
            VALUES
                (710, 'Parcels', '', 'public', 'parcels', 'gid', 'geom', 3857, 'Polygon', 3857),
                (711, 'ExternalFeatures', '', 'external_schema', 'features', 'fid', 'shape', 4326, 'Point', 4326);
            """);

        var parcels = ReadStorageMapping(snapshot, 710);
        parcels.SchemaName.Should().Be("public");
        parcels.TableName.Should().Be("parcels");
        parcels.PrimaryKeyColumn.Should().Be("gid");
        parcels.GeometryColumn.Should().Be("geom");
        parcels.StorageSrid.Should().Be(3857);
        parcels.AttributesColumn.Should().BeNull();
        parcels.LayerDiscriminatorColumn.Should().BeNull();

        var external = ReadStorageMapping(snapshot, 711);
        external.SchemaName.Should().Be("external_schema");
        external.TableName.Should().Be("features");
        external.PrimaryKeyColumn.Should().Be("fid");
        external.GeometryColumn.Should().Be("shape");
        external.AttributesColumn.Should().BeNull();
        external.LayerDiscriminatorColumn.Should().BeNull();
        IsServerManagedLayer(snapshot, 710).Should().BeFalse();
        IsServerManagedLayer(snapshot, 711).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_ZeroStorageSrid_UsesLayerSrid()
    {
        var snapshot = await LoadCompatSnapshotAsync(schema => $$"""
            INSERT INTO "{{schema}}".layers (
                layer_id, layer_name, description, table_schema, table_name, storage_srid, geometry_type, srid
            )
            VALUES
                (716, 'UnsetManagedSrid', '', '{{schema}}', 'features', 0, 'Point', 3857),
                (717, 'UnsetSourceSrid', '', 'public', 'parcels', 0, 'Polygon', 3857);
            """);

        ReadStorageMapping(snapshot, 716).StorageSrid.Should().Be(3857);
        ReadStorageMapping(snapshot, 717).StorageSrid.Should().Be(3857);
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_ExtentInAnotherSrid_OmitsBboxAndKeepsHealthyLayers()
    {
        var snapshot = await LoadCompatSnapshotAsync(schema => $$"""
            INSERT INTO "{{schema}}".layers (
                layer_id, layer_name, description, table_schema, table_name, geometry_type, srid, extent
            )
            VALUES
                (718, 'UnknownSrid', '', '{{schema}}', 'features', 'Point', 987654, ST_MakeEnvelope(-158, 21, -157, 22, 4326)),
                (719, 'WorldExtentOnConicSrid', '', '{{schema}}', 'features', 'Point', 5070, ST_MakeEnvelope(-180, -90, 180, 90, 4326)),
                (720, 'Healthy', '', '{{schema}}', 'features', 'Point', 4326, ST_MakeEnvelope(-158, 21, -157, 22, 4326));
            """);

        ReadLayerBbox(snapshot, 718).Should().BeNull();
        ReadLayerBbox(snapshot, 719).Should().BeNull();
        ReadLayerBbox(snapshot, 720)!.West.Should().Be(-158);
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_ProjectedLayerWithWgs84Extent_TransformsBboxToLayerSrid()
    {
        var snapshot = await LoadCompatSnapshotAsync(schema => $$"""
            INSERT INTO "{{schema}}".layers (
                layer_id, layer_name, description, table_schema, table_name,
                geometry_type, srid, extent
            )
            VALUES (
                712, 'WebMercatorLayer', '', '{{schema}}', 'features',
                'Point', 3857, ST_MakeEnvelope(-158, 21, -157, 22, 4326)
            );
            """);

        var bbox = ReadLayerBbox(snapshot, 712);

        bbox.Should().NotBeNull();
        bbox!.West.Should().BeLessThan(-17_000_000);
        bbox.East.Should().BeLessThan(-17_000_000);
        bbox.South.Should().BeGreaterThan(2_000_000);
        bbox.North.Should().BeGreaterThan(2_000_000);
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_DisabledAndExternalConnectionLayersAndHiddenFields_AreHandledCorrectly()
    {
        var snapshot = await LoadCompatSnapshotAsync(schema => $$"""
            INSERT INTO "{{schema}}".layers (
                layer_id, layer_name, description, table_schema, table_name,
                geometry_type, srid, enabled, source_connection_id
            )
            VALUES
                (713, 'ActiveLayer', '', '{{schema}}', 'features', 'Point', 4326, TRUE, NULL),
                (714, 'DisabledLayer', '', '{{schema}}', 'features', 'Point', 4326, FALSE, NULL),
                (715, 'ExternalConnLayer', '', 'public', 'remote_tbl', 'Point', 4326, TRUE, '11111111-1111-1111-1111-111111111111');
            INSERT INTO "{{schema}}".layer_fields (layer_id, field_name, field_type, field_order, nullable, hidden)
            VALUES
                (713, 'name', 'String', 0, true, false),
                (713, 'secret_code', 'String', 1, true, true);
            """);

        snapshot.Graph.Resources.Should().Contain(r => r.Metadata.Id == "res-layer-713");
        snapshot.Graph.Resources.Should().NotContain(r => r.Metadata.Id == "res-layer-714");
        snapshot.Graph.Resources.Should().NotContain(r => r.Metadata.Id == "res-layer-715");
        var active = snapshot.Graph.Resources.Single(r => r.Metadata.Id == "res-layer-713");
        active.SchemaFields.Single(f => f.Name == "name").Hidden.Should().BeFalse();
        active.SchemaFields.Single(f => f.Name == "secret_code").Hidden.Should().BeTrue();
    }

    private async Task<MetadataV2GraphSnapshot> LoadCompatSnapshotAsync(Func<string, string> seedSql)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await CreateV1CatalogTablesAsync(fixture.DataSource, schema);
            await ExecuteAsync(fixture.DataSource, schema, seedSql(schema));
            var store = new PostgresMetadataV2GraphStore(
                new TestConnectionProvider(fixture.DataSource, schema), "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);
            return (await store.GetCurrentAsync())!;
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static FeatureStorageMapping ReadStorageMapping(MetadataV2GraphSnapshot snapshot, int layerId)
        => FeatureStorageMapping.FromMetadata(LayerResource(snapshot, layerId), LayerBinding(snapshot, layerId));

    private static bool IsServerManagedLayer(MetadataV2GraphSnapshot snapshot, int layerId)
        => FeatureStorageMapping.IsServerManagedTable(LayerResource(snapshot, layerId), LayerBinding(snapshot, layerId));

    private static MetadataV2Bbox? ReadLayerBbox(MetadataV2GraphSnapshot snapshot, int layerId)
        => LayerResource(snapshot, layerId).ReadBbox();

    private static MetadataV2Object LayerResource(MetadataV2GraphSnapshot snapshot, int layerId)
        => snapshot.Graph.Resources.Single(r => r.Metadata.Id == $"res-layer-{layerId}");

    private static MetadataV2StorageBinding LayerBinding(MetadataV2GraphSnapshot snapshot, int layerId)
        => snapshot.Graph.StorageBindings.Single(b => b.Metadata.Id == $"storage-layer-{layerId}");
}
