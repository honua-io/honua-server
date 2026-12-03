// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportSubtypePersistenceTests
{
    [IntegrationTest]
    public async Task ImportLayerAsync_PublicationCommitFails_LeavesNeitherFolderNorServiceInTheCatalog()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportCommitFailure");
        var trigger = $"reject_import_{Guid.NewGuid():N}";
        await EnsureCatalogSchemaAsync();
        await CoreMigrationTestFixture.ApplyMetadataV2Async(fixture, "honua");
        var store = new PostgresMetadataV2GraphStore(new FixtureConnectionProvider(fixture), $"CommitFailure-{Guid.NewGuid():N}",
            FixtureBypassDatabaseSchemaGuard.Instance);
        var initial = await store.GetCurrentAsync();
        const string sourceUrl = "https://example.com/arcgis/rest/services/Survey/Parcels/FeatureServer";
        var target = GeoservicesImportTargetPlanner.Plan(initial.Graph, new()
        {
            ServiceUrl = sourceUrl,
            ServiceName = $"failed_{Guid.NewGuid():N}",
            PublicName = "Parcels"
        }, null);
        try
        {
            await fixture.ApplyGlobalSeedSqlAsync($"""
                CREATE FUNCTION "{schema}".reject_import_publication() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.table_schema = TG_ARGV[0] AND NEW.table_name = TG_ARGV[1] THEN
                        RAISE EXCEPTION 'Publication commit rejected by the test' USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE CONSTRAINT TRIGGER "{trigger}" AFTER INSERT ON honua.layers
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                EXECUTE FUNCTION "{schema}".reject_import_publication('{schema}', 'failed_parcels');
                """);
            using var handler = new SubtypeFeatureServerHandler(false, false, false, false, false,
                "/arcgis/rest/services/Survey/Parcels/FeatureServer");
            var importer = CreateService(store, schema, false, handler: handler);
            var result = await importer.ImportLayerAsync(new GeoservicesImportRequest
            {
                ServiceUrl = sourceUrl,
                LayerId = 0,
                TableName = "failed_parcels",
                TargetSchema = schema,
                BatchSize = 10,
                MaxRetries = 0,
                ServiceName = target.ServiceName,
                Target = target
            });

            result.DataCommitted.Should().BeTrue(result.ErrorMessage);
            result.PublishedLayerId.Should().BeNull();
            var after = await store.GetCurrentAsync();
            after.Graph.Services.Should().NotContain(service => service.Metadata.Id == target.ServiceId,
                "the catalog change commits with the layer rows or not at all");
            after.Graph.Folders.Should().NotContain(folder => folder.Metadata.Id == target.FolderId);
            after.Graph.Services.Select(service => service.Metadata.Id).Should().Contain(initial.Graph.Services.Select(service => service.Metadata.Id));
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DROP TRIGGER IF EXISTS \"{trigger}\" ON honua.layers;");
            await CleanupCatalogAsync(target.ServiceName);
            await fixture.DropSchemaAsync(schema);
        }
    }
}
