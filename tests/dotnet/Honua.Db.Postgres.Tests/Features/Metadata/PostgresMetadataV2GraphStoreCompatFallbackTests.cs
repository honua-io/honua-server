// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Metadata;

[Collection("Database")]
public sealed partial class PostgresMetadataV2GraphStoreCompatFallbackTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task SaveAsync_RootBootstrapWithNullLegacyBounds_PersistsSnapshot()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(fixture.DataSource, schema, "cite_features", 700, "CITE Features");
            await ExecuteAsync(fixture.DataSource, schema, $"UPDATE \"{schema}\".layers SET extent = NULL;");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider, "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);

            var saved = await store.SaveAsync(new MetadataV2Graph { Environment = "Test" }, expectedEtag: null);

            (await store.TryGetPersistedCurrentAsync()).Should().NotBeNull();
            saved.Graph.Folders.Should().BeEmpty();
            saved.Graph.ServicePathAliases.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task SaveAsync_FirstFolderWithNullLegacyBounds_PreservesSeededCatalog()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(fixture.DataSource, schema, "cite_features", 700, "CITE Features");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider, "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);
            var legacy = (await store.GetCurrentAsync()).Graph;
            var candidate = legacy with
            {
                Folders = [new MetadataV2Folder
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "folder-first", Name = "First" }
                }]
            };
            await ExecuteAsync(fixture.DataSource, schema, $"UPDATE \"{schema}\".layers SET extent = NULL;");

            var saved = await store.SaveAsync(candidate, expectedEtag: null);

            saved.Graph.Folders.Should().ContainSingle().Which.Metadata.Id.Should().Be("folder-first");
            saved.Graph.Services.Should().BeEquivalentTo(legacy.Services);
            (await store.TryGetPersistedCurrentAsync()).Should().NotBeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NullLegacyBounds_MaterializesResourcesWithoutBbox()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(fixture.DataSource, schema, "cite_features", 700, "CITE Features");
            await ExecuteAsync(fixture.DataSource, schema, $"UPDATE \"{schema}\".layers SET extent = NULL;");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider, "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);

            var snapshot = await store.GetCurrentAsync();

            snapshot.Graph.Resources.Should().HaveCount(2);
            snapshot.Graph.Resources.Should().OnlyContain(resource =>
                resource.Spatial != null && resource.Spatial.Bbox == null &&
                resource.Spatial.SpatialReference != null && resource.Spatial.SpatialReference.Srid == 4326);
            (await store.TryGetPersistedCurrentAsync()).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task SaveAndStageAsync_OrganizedBootstrap_RejectLegacyPathRebinding()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(fixture.DataSource, schema, "cite_features", 700, "CITE Features");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider, "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);
            var legacy = (await store.GetCurrentAsync()).Graph;
            var candidate = legacy with
            {
                Services = legacy.Services.Select(service => service with
                {
                    Metadata = service.Metadata with { Id = "replacement-" + service.Metadata.Id, Name = "replacement" },
                    PublicName = "cite_features"
                }).ToArray(),
                Publications = legacy.Publications.Select(publication => publication with
                {
                    ServiceId = "replacement-" + publication.ServiceId
                }).ToArray()
            };

            var save = () => store.SaveAsync(candidate, expectedEtag: null);
            var stage = () => store.StageAsync(candidate);
            await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reservation*");
            await stage.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reservation*");
            (await store.TryGetPersistedCurrentAsync()).Should().BeNull();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NoV2SnapshotButV1CatalogPresent_SynthesizesCompatSnapshotFromV1()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(fixture.DataSource, schema, serviceName: "cite_features", layerId: 700, layerName: "CITE Features");

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            // Exercise compatibility fallback without a metadata_v2_current row for this schema.
            var snapshot = await store.GetCurrentAsync();

            snapshot.Should().NotBeNull();
            snapshot.Graph.Environment.Should().Be("Test");

            // The OGC API Features collections path walks IsPrimary OgcFeatures publications and
            // resolves them to resources + storage layer ids. Assert the synthesized graph carries
            // an OGC-API-Features service, a feature resource, and an ogc-collection publication for
            // the seeded V1 layer so /collections, the collection detail, and items all resolve.
            snapshot.Graph.Services.Should().Contain(s => s.ServiceType == MetadataV2ServiceType.OgcApiFeatures,
                "the compat snapshot must expose an OGC API Features service so /collections resolves");

            var resource = snapshot.Graph.Resources.Should()
                .ContainSingle(r => r.Metadata.Id == "res-layer-700").Which;
            resource.Metadata.Name.Should().Be("CITE Features");
            resource.ReadBbox().Should().BeEquivalentTo(new MetadataV2Bbox
            {
                West = -180,
                South = -90,
                East = 180,
                North = 90
            });

            var ogcPublication = snapshot.Graph.Publications.Should()
                .ContainSingle(p => p.Metadata.Id == "pub-cite-features-ogc-700").Which;
            ogcPublication.ResourceId.Should().Be("res-layer-700");
            ogcPublication.LayerIndex.Should().Be(700, "the items/query path resolves the storage layer id from LayerIndex");

            // The shared-`features` storage binding must carry the discriminator/geometry/attributes
            // columns so the storage-mapped reader projects geometry and constrains reads to the layer.
            var binding = snapshot.Graph.StorageBindings.Should()
                .ContainSingle(b => b.Metadata.Id == "storage-layer-700").Which;
            binding.StorageLayerId.Should().Be(700);

            // ImageServer resolves the raster sidecar through its storage binding's integer
            // storage-layer handle. The compat compiler must preserve the V1 layer id here;
            // otherwise the service exists in metadata but the resolver reports that
            // ImageServer is not enabled.
            var imageBinding = snapshot.Graph.StorageBindings.Should()
                .ContainSingle(b => b.Metadata.Id == "storage-image-layer-700").Which;
            imageBinding.StorageLayerId.Should().Be(700);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NoV2Snapshot_ProjectsV1EditCapabilitiesIntoFeatureServiceAndPublication()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(
                fixture.DataSource,
                schema,
                serviceName: "legacy_editable",
                layerId: 702,
                layerName: "Legacy Editable");
            await ExecuteAsync(fixture.DataSource, schema, $"""
                UPDATE "{schema}".services
                SET capabilities = ARRAY['Query', 'Create', 'Update', 'Delete']
                WHERE service_name = 'legacy_editable';
                """);

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider,
                environment: "Test",
                schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName: schema);

            var snapshot = await store.GetCurrentAsync();

            var featureService = snapshot.Graph.Services.Should()
                .ContainSingle(service => service.Metadata.Id == "svc-legacy-editable-feature").Which;
            featureService.Options.Should().ContainKey("capabilities");
            featureService.Options!["capabilities"].EnumerateArray()
                .Select(value => value.GetString())
                .Should().Equal("Query", "Create", "Update", "Delete");

            snapshot.Graph.Publications.Should()
                .ContainSingle(publication => publication.Metadata.Id == "pub-legacy-editable-feature-702").Which
                .Capabilities.Should().Equal("Query", "Create", "Update", "Delete");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NoV2Snapshot_IncludesTerrainAndElevationProtocolsOnFeatureAndImageServices()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(
                fixture.DataSource,
                schema,
                serviceName: "terrain_svc",
                layerId: 705,
                layerName: "Elevation DEM");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(
                provider, "Test", FixtureBypassDatabaseSchemaGuard.Instance, schema);

            var snapshot = await store.GetCurrentAsync();

            foreach (var serviceId in new[] { "svc-terrain-svc-feature", "svc-terrain-svc-image" })
            {
                var service = snapshot.Graph.Services.Should()
                    .ContainSingle(candidate => candidate.Metadata.Id == serviceId).Which;
                service.Protocols.Should().Contain(["Terrain", "Elevation"]);
                service.EnabledProtocols.Should().Contain(["Terrain", "Elevation"]);
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_WhenV2SnapshotActivated_ServesActivatedSnapshotNotCompat()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            // Seed a V1 catalog that WOULD compile to a compat snapshot, so the test proves the
            // activated v2 snapshot takes precedence rather than merely that one path works.
            await SeedV1CatalogAsync(fixture.DataSource, schema, serviceName: "legacy_v1", layerId: 800, layerName: "Legacy V1 Layer");

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            // Activate a real v2 snapshot in the explicitly migrated fixture. Its single
            // resource id is intentionally NOT one the compat compiler
            // would emit (res-layer-800), so we can tell the two paths apart.
            var graph = new MetadataV2Graph
            {
                Environment = "Test",
                Revision = 1,
                GeneratedAt = DateTimeOffset.UtcNow,
                Resources =
                [
                    new MetadataV2Object
                    {
                        Metadata = new MetadataV2ObjectMetadata { Id = "res-activated-v2", Name = "activated-v2-layer" },
                        Type = MetadataV2ObjectType.FeatureDataset,
                    },
                ],
            };
            await store.SaveAsync(graph, expectedEtag: null);

            // A fresh store instance avoids any in-process cache so the read goes back to Postgres.
            var readStore = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);
            var snapshot = await readStore.GetCurrentAsync();

            snapshot.Graph.Resources.Should().ContainSingle()
                .Which.Metadata.Id.Should().Be("res-activated-v2",
                    "the activated v2 snapshot must take precedence over the V1 compat fallback");
            snapshot.Graph.Resources.Should().NotContain(r => r.Metadata.Id == "res-layer-800",
                "the compat fallback must not run when a v2 snapshot is activated");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task SaveAsync_V1OnlyFirstMutation_RequiresExactSynthesizedCompatibilityEtag()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await SeedV1CatalogAsync(
                fixture.DataSource, schema, serviceName: "legacy_upgrade", layerId: 801, layerName: "Legacy Upgrade");
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);
            var compatibility = await store.GetCurrentAsync();
            var firstMutation = compatibility.Graph with
            {
                Revision = 1,
                GeneratedAt = DateTimeOffset.UtcNow,
                Resources =
                [
                    .. compatibility.Graph.Resources,
                    new MetadataV2Object
                    {
                        Metadata = new MetadataV2ObjectMetadata { Id = "res-first-v2", Name = "first-v2-mutation" },
                        Type = MetadataV2ObjectType.FeatureDataset,
                    },
                ],
            };

            Func<Task> wrongEtag = () => store.SaveAsync(firstMutation, expectedEtag: "wrong-v1-compat-etag");
            await wrongEtag.Should().ThrowAsync<InvalidOperationException>();
            (await store.TryGetPersistedCurrentAsync()).Should().BeNull(
                "a wrong compatibility ETag must not bootstrap a v2 pointer");

            var saved = await store.SaveAsync(firstMutation, expectedEtag: compatibility.Etag);
            saved.Graph.Revision.Should().Be(1);
            saved.Graph.Resources.Should().Contain(resource => resource.Metadata.Id == "res-first-v2");

            var persisted = await store.TryGetPersistedCurrentAsync();
            persisted.Should().NotBeNull();
            persisted!.Etag.Should().Be(saved.Etag);
            persisted.Graph.Resources.Should().Contain(resource => resource.Metadata.Id == "res-layer-801",
                "the first v2 mutation must preserve the V1 compatibility base");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task SaveAsync_EmptyFirstMutation_RequiresExactSyntheticEmptyEtag()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);
            var empty = await store.GetCurrentAsync();
            empty.Etag.Should().NotBeNullOrEmpty();
            var firstMutation = empty.Graph with
            {
                Revision = 1,
                GeneratedAt = DateTimeOffset.UtcNow,
                Resources =
                [
                    new MetadataV2Object
                    {
                        Metadata = new MetadataV2ObjectMetadata { Id = "res-first-empty", Name = "first-empty-mutation" },
                        Type = MetadataV2ObjectType.FeatureDataset,
                    },
                ],
            };

            Func<Task> wrongEtag = () => store.SaveAsync(firstMutation, expectedEtag: "wrong-empty-etag");
            await wrongEtag.Should().ThrowAsync<InvalidOperationException>();
            (await store.TryGetPersistedCurrentAsync()).Should().BeNull(
                "a wrong empty ETag must not bootstrap a v2 pointer");

            var saved = await store.SaveAsync(firstMutation, expectedEtag: empty.Etag);
            saved.Graph.Revision.Should().Be(1);
            saved.Graph.Resources.Should().ContainSingle(resource => resource.Metadata.Id == "res-first-empty");

            var persisted = await store.TryGetPersistedCurrentAsync();
            persisted.Should().NotBeNull();
            persisted!.Etag.Should().Be(saved.Etag);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_BareLayerWithNoServicePublication_StillSynthesizesCollection()
    {
        // The CITE OGC API Features seed (docker/cite/ogc-api-features/seed.sql) inserts ONLY
        // honua.layers — no honua.services / honua.service_layers rows. Pre-cutover the
        // collections path listed that bare layer as a collection; the compat synthesis must
        // do the same (attaching a synthetic per-layer OGC service) so /collections is 200.
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await CreateV1CatalogTablesAsync(fixture.DataSource, schema);
            await ExecuteAsync(fixture.DataSource, schema, $"""
                INSERT INTO "{schema}".layers (
                    layer_id, layer_name, description, table_schema, table_name,
                    geometry_type, srid, extent, default_visibility, metadata
                )
                VALUES (
                    0, 'CITE Features', 'Bare layer with no service publication', '{schema}', 'features',
                    'Point', 4326, ST_MakeEnvelope(-180, -90, 180, 90, 4326), TRUE,
                    jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
                );
                """);

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            var snapshot = await store.GetCurrentAsync();

            snapshot.Graph.Services.Should().Contain(s => s.ServiceType == MetadataV2ServiceType.OgcApiFeatures,
                "a bare honua.layers row must still surface an OGC API Features service");
            snapshot.Graph.Resources.Should().ContainSingle(r => r.Metadata.Id == "res-layer-0")
                .Which.Metadata.Name.Should().Be("CITE Features");
            snapshot.Graph.Publications.Should().Contain(
                p => p.ResourceId == "res-layer-0" && p.PublicationType == MetadataV2LayerType.OgcCollection,
                "the bare layer must be published as an OGC collection so /collections lists it");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_LayerMetadataProtocolObjects_AreCarriedIntoResourceExtensions()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            await CreateV1CatalogTablesAsync(fixture.DataSource, schema);
            await ExecuteAsync(fixture.DataSource, schema, $$"""
                INSERT INTO "{{schema}}".layers (
                    layer_id, layer_name, description, table_schema, table_name,
                    geometry_type, srid, extent, default_visibility, metadata
                )
                VALUES
                    (0, 'Declared', '', '{{schema}}', 'features', 'Point', 4326, NULL, TRUE,
                     '{"wms":{"dimensions":[{"name":"elevation","units":"m","extent":"0/10/1"}]},"wmts":{"queryable":false},"wfs":{"namespace":{"prefix":"ex","uri":"https://example.test/x"} } }'::jsonb),
                    (1, 'Plain', '', '{{schema}}', 'features', 'Point', 4326, NULL, TRUE, '{"wms":"not-an-object"}'::jsonb),
                    (2, 'NoMetadata', '', '{{schema}}', 'features', 'Point', 4326, NULL, TRUE, NULL);
                """);
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            var resources = (await store.GetCurrentAsync()).Graph.Resources.ToDictionary(r => r.Metadata.Id, r => r.Extensions);

            resources["res-layer-0"].Keys.Should().BeEquivalentTo("wms", "wmts", "wfs");
            resources["res-layer-0"]["wfs"].GetProperty("namespace").GetProperty("prefix").GetString().Should().Be("ex");
            resources["res-layer-0"]["wms"].GetProperty("dimensions")[0].GetProperty("extent").GetString().Should().Be("0/10/1");
            resources["res-layer-0"]["wmts"].GetProperty("queryable").GetBoolean().Should().BeFalse();
            resources["res-layer-1"].Should().BeEmpty();
            resources["res-layer-2"].Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NoV2SnapshotAndEmptyV1Catalog_ReturnsEmptySnapshot()
    {
        // A freshly deployed server with zero published datasets must get an
        // empty-but-valid snapshot, so every catalog-style endpoint (STAC,
        // /rest/services, /ogc/features/collections, …) returns 200 with zero items
        // instead of an HTTP 500 from an InvalidOperationException.
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            // V1 catalog tables exist but contain no published service layers.
            await CreateV1CatalogTablesAsync(fixture.DataSource, schema);

            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            var snapshot = await store.GetCurrentAsync();

            snapshot.Should().NotBeNull();
            snapshot.Graph.Services.Should().BeEmpty("an empty server should have no services");
            snapshot.Graph.Resources.Should().BeEmpty("an empty server should have no resources");
            snapshot.Graph.Publications.Should().BeEmpty("an empty server should have no publications");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_NoV2SnapshotAndNoV1Tables_ReturnsEmptySnapshot()
    {
        // When the V1 catalog tables are absent (v2-only fresh database or pre-migration
        // container), the store should still return an empty snapshot rather than 500ing.
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            // Do NOT create V1 catalog tables — simulate a v2-only fresh database.
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            var snapshot = await store.GetCurrentAsync();

            snapshot.Should().NotBeNull();
            snapshot.Graph.Services.Should().BeEmpty("a fresh v2-only database should have no services");
            snapshot.Graph.Resources.Should().BeEmpty("a fresh v2-only database should have no resources");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task GetCurrentAsync_ActivatedSnapshotFailsToMaterialize_StillThrows()
    {
        // The empty-snapshot fallback must apply ONLY when no snapshot
        // exists. A snapshot that IS activated in the database but cannot be materialized
        // (corrupt/empty document) is a genuine failure and must keep erroring — silently
        // serving an empty catalog would mask data loss.
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresMetadataV2GraphStoreCompatFallbackTests));
        try
        {
            await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, schema);
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);

            // Activate a real snapshot in the explicitly migrated fixture, then corrupt the
            // stored document so materialization fails on the next read.
            var graph = new MetadataV2Graph
            {
                Environment = "Test",
                Revision = 1,
                GeneratedAt = DateTimeOffset.UtcNow,
            };
            await store.SaveAsync(graph, expectedEtag: null);
            await ExecuteAsync(fixture.DataSource, schema, $"""
                UPDATE "{schema}".metadata_v2_snapshots SET document = 'null'::jsonb
                WHERE environment = 'Test' AND revision = 1;
                """);

            // A fresh store instance avoids the in-process cache so the read hits Postgres.
            var readStore = new PostgresMetadataV2GraphStore(provider, environment: "Test", schemaGuard: FixtureBypassDatabaseSchemaGuard.Instance, schemaName: schema);
            var act = () => readStore.GetCurrentAsync().AsTask();

            await act.Should().ThrowAsync<InvalidDataException>(
                "an activated-but-unloadable snapshot must surface an error, not an empty catalog");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task SeedV1CatalogAsync(
        NpgsqlDataSource dataSource,
        string schema,
        string serviceName,
        int layerId,
        string layerName)
    {
        await CreateV1CatalogTablesAsync(dataSource, schema);

        await ExecuteAsync(dataSource, schema, $"""
            INSERT INTO "{schema}".services (
                service_name, description, srid, max_record_count,
                supported_formats, capabilities, service_extent, metadata
            )
            VALUES (
                '{serviceName}', 'Compat fallback service', 4326, 1000,
                ARRAY['JSON', 'GeoJSON'], ARRAY['Query'],
                ST_MakeEnvelope(-180, -90, 180, 90, 4326),
                jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
            );
            """);

        await ExecuteAsync(dataSource, schema, $"""
            INSERT INTO "{schema}".layers (
                layer_id, layer_name, description, table_schema, table_name,
                geometry_type, srid, extent, default_visibility, metadata
            )
            VALUES (
                {layerId}, '{layerName}', 'Compat fallback layer', '{schema}', 'features',
                'Point', 4326, ST_MakeEnvelope(-180, -90, 180, 90, 4326), TRUE,
                jsonb_build_object('accessPolicy', jsonb_build_object('allowAnonymous', true))
            );
            """);

        await ExecuteAsync(dataSource, schema, $"""
            INSERT INTO "{schema}".service_layers (service_name, layer_id, layer_order)
            VALUES ('{serviceName}', {layerId}, 0);
            """);

        await ExecuteAsync(dataSource, schema, $"""
            INSERT INTO "{schema}".layer_fields (layer_id, field_name, field_type, field_order, nullable, description)
            VALUES
                ({layerId}, 'objectid', 'Integer', 0, false, 'Object ID'),
                ({layerId}, 'name', 'String', 1, true, 'Name'),
                ({layerId}, 'geometry', 'Geometry', 2, true, 'Geometry');
            """);
    }

    private static async Task CreateV1CatalogTablesAsync(NpgsqlDataSource dataSource, string schema)
    {
        // CREATE EXTENSION is database-global, but this static helper only has a raw
        // dataSource/schema and no PostgresFixture handle to reach the shared seed advisory
        // lock. It is idempotent (postgis is pre-created by the test container), so it is left
        // unlocked here rather than threading a fixture through every call site.
        await ExecuteAsync(dataSource, schema, "CREATE EXTENSION IF NOT EXISTS postgis;");

        await ExecuteAsync(dataSource, schema, $$"""
            CREATE TABLE IF NOT EXISTS "{{schema}}".services (
                service_name VARCHAR(64) PRIMARY KEY,
                description TEXT NOT NULL DEFAULT '',
                srid INT NOT NULL DEFAULT 4326,
                max_record_count INT NOT NULL DEFAULT 1000,
                supported_formats TEXT[] NOT NULL DEFAULT '{JSON,GeoJSON}',
                capabilities TEXT[] NOT NULL DEFAULT '{Query,Extract}',
                service_extent GEOMETRY,
                metadata JSONB
            );
            """);

        await ExecuteAsync(dataSource, schema, $$"""
            CREATE TABLE IF NOT EXISTS "{{schema}}".layers (
                layer_id INT PRIMARY KEY,
                layer_name TEXT NOT NULL,
                description TEXT,
                table_schema TEXT NOT NULL DEFAULT current_schema(),
                table_name TEXT NOT NULL,
                primary_key_column TEXT NOT NULL DEFAULT 'objectid',
                geometry_column TEXT DEFAULT 'geometry',
                storage_srid INT,
                storage_options JSONB NOT NULL DEFAULT '{}'::jsonb,
                geometry_type TEXT NOT NULL,
                srid INT NOT NULL DEFAULT 4326,
                extent GEOMETRY,
                default_visibility BOOLEAN NOT NULL DEFAULT TRUE,
                enabled BOOLEAN NOT NULL DEFAULT TRUE,
                source_connection_id UUID,
                metadata JSONB
            );
            """);

        await ExecuteAsync(dataSource, schema, $"""
            CREATE TABLE IF NOT EXISTS "{schema}".service_layers (
                service_name VARCHAR(64) NOT NULL REFERENCES "{schema}".services(service_name) ON DELETE CASCADE,
                layer_id INT NOT NULL REFERENCES "{schema}".layers(layer_id) ON DELETE CASCADE,
                layer_order INT NOT NULL,
                PRIMARY KEY (service_name, layer_id)
            );
            """);

        await ExecuteAsync(dataSource, schema, $"""
            CREATE TABLE IF NOT EXISTS "{schema}".layer_fields (
                layer_id INT NOT NULL REFERENCES "{schema}".layers(layer_id) ON DELETE CASCADE,
                field_name VARCHAR(64) NOT NULL,
                field_type VARCHAR(32) NOT NULL,
                field_order INT NOT NULL,
                max_length INT,
                nullable BOOLEAN NOT NULL DEFAULT TRUE,
                hidden BOOLEAN NOT NULL DEFAULT FALSE,
                default_value TEXT,
                description TEXT,
                PRIMARY KEY (layer_id, field_name)
            );
            """);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string schema, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var setPath = connection.CreateCommand();
        setPath.CommandText = $"SET search_path TO \"{schema}\", public;";
        await setPath.ExecuteNonQueryAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return conn;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            try
            {
                var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (conn, tx);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }
}
