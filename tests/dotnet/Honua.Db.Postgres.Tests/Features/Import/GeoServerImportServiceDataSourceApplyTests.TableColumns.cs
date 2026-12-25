// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceDataSourceApplyTests
{
    [Collection("Database")]
    public sealed class TableColumns(PostgresFixture fixture)
    {
        [IntegrationTheory]
        [InlineData("roads_exact", "road_name TEXT, geom geometry(LineString, 4326)", null)]
        [InlineData("roads_folded", "\"Road_Name\" TEXT, geom geometry(LineString, 4326)", null)]
        [InlineData("roads_other_shape_name", "road_name TEXT, shape geometry(LineString, 4326)", null)]
        [InlineData("roads_wider", "road_name TEXT, surveyor TEXT, geom geometry(LineString, 4326)", "surveyor")]
        [InlineData("roads_twice", "road_name TEXT, \"ROAD_NAME\" TEXT, geom geometry(LineString, 4326)", "ROAD_NAME")]
        [InlineData("roads_second_shape", "road_name TEXT, geom geometry(LineString, 4326), draft geometry(LineString, 4326)", "draft")]
        [InlineData("roads_other", "street TEXT, geom geometry(LineString, 4326)", "road_name")]
        public async Task ImportConfigurationAsync_CopiesOnlyATableWithTheAttributesTheLayerLists(
            string table, string columns, string? reportedColumn)
        {
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"CREATE TABLE {schema}.{table} (objectid SERIAL PRIMARY KEY, {columns}); INSERT INTO {schema}.{table} DEFAULT VALUES;");

                var step = await ImportRoadsAsync(schema, string.Empty, table);

                step.Outcome.Should().Be(reportedColumn is null ? "applied" : "manual-review");
                step.Message.Should().Contain(reportedColumn ?? "Copied 1 feature rows");
                (await ScalarAsync(schema, $"SELECT count(*) FROM honua.migration_feature_copies WHERE source_schema = '{schema}'"))
                    .Should().Be(reportedColumn is null ? 1 : 0);
            });
        }

        [IntegrationTest]
        public async Task ImportConfigurationAsync_TableWasRebuiltAfterItWasCopied_DoesNotPublishTheEarlierCopy()
        {
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"CREATE TABLE {schema}.roads (objectid SERIAL PRIMARY KEY, road_name TEXT, surveyor TEXT, geom geometry(LineString, 4326));");
                (await ImportRoadsAsync(schema, """{ "name": "surveyor" }, """)).Outcome.Should().Be("applied");
                await ExecuteAsync(schema, $"ALTER TABLE {schema}.roads DROP COLUMN surveyor;");

                var step = await ImportRoadsAsync(schema, string.Empty);

                step.Outcome.Should().Be("manual-review");
                step.Message.Should().Contain("where an earlier import put this layer, differ from");
            });
        }

        [IntegrationTest]
        public async Task ImportConfigurationAsync_ViewWithAnObjectIdColumn_CopiesTheView()
        {
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"""
                    CREATE TABLE {schema}.road_rows (objectid SERIAL PRIMARY KEY, road_name TEXT, geom geometry(LineString, 4326));
                    CREATE VIEW {schema}.roads AS SELECT objectid, road_name, geom FROM {schema}.road_rows;
                    """);

                (await ImportRoadsAsync(schema, string.Empty)).Outcome.Should().Be("applied");
            });
        }

        [IntegrationTest]
        public async Task ImportConfigurationAsync_TableLoadedByAFileImport_CopiesItWithItsColumnComments()
        {
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"""
                    CREATE TABLE {schema}.roads (
                        objectid SERIAL PRIMARY KEY, road_name_1 TEXT, geometry geometry(LineString, 4326), properties JSONB, created_at TIMESTAMPTZ);
                    COMMENT ON COLUMN {schema}.roads.road_name_1 IS 'honua:source-name:road_name';
                    COMMENT ON COLUMN {schema}.roads.properties IS 'honua:import-bookkeeping:v1';
                    COMMENT ON COLUMN {schema}.roads.created_at IS 'honua:import-bookkeeping:v1';
                    """);

                (await ImportRoadsAsync(schema, string.Empty)).Outcome.Should().Be("applied");

                (await ScalarAsync(schema, $"""
                    SELECT count(col_description(to_regclass('honua_data.' || quote_ident(target_table)), attnum))
                    FROM honua.migration_feature_copies
                    JOIN pg_attribute ON attrelid = to_regclass('honua_data.' || quote_ident(target_table)) AND attnum > 0
                    WHERE source_schema = '{schema}'
                    """)).Should().Be(3);
            });
        }

        [IntegrationTest]
        public async Task ImportConfigurationAsync_DryRunOverATableWithMoreColumns_SaysThatTheLayerNeedsReview()
        {
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"CREATE TABLE {schema}.roads (objectid SERIAL PRIMARY KEY, road_name TEXT, surveyor TEXT, geom geometry(LineString, 4326));");
                var catalog = WithRoadsFeatureType(WithDataStoreSchema(LoadFixture("CatalogApplySlice"), schema), "roads");

                var result = await DatabaseIntegration.CreateServiceForFixture(new FixtureHttpHandler(catalog.Responses), fixture.ConnectionString, schema)
                    .ImportConfigurationAsync(ApplyRequest(catalog) with { DryRun = true });

                result.ImportedResources.Single(static resource => resource.ResourceType == "Layer")
                    .Notes.Should().StartWith("Would need manual review.").And.Contain("surveyor");
                result.ApplyPlan!.Steps.Single(static step => step.SourceId == "layer:ops:roads").Disposition.Should().Be("manual-review");
            });
        }

        [IntegrationTest]
        public async Task ImportConfigurationAsync_DatastoreExposesKeysButTheLayerOmitsThem_LeavesTheLayerForReview()
        {
            const string storePath = "/geoserver/rest/workspaces/ops/datastores/pg.json";
            await RunInSchemaAsync(async schema =>
            {
                await ExecuteAsync(schema, $"CREATE TABLE {schema}.roads (objectid SERIAL PRIMARY KEY, road_name TEXT, geom geometry(LineString, 4326));");
                var catalog = WithRoadsFeatureType(WithDataStoreSchema(LoadFixture("CatalogApplySlice"), schema), "roads");
                var responses = new Dictionary<string, string>(catalog.Responses, StringComparer.Ordinal);
                responses[storePath] = responses[storePath].Replace(
                    """{"@key":"schema",""", """{"@key":"Expose primary keys","$":"true"},{"@key":"schema",""", StringComparison.Ordinal);

                var result = await DatabaseIntegration.CreateServiceForFixture(new FixtureHttpHandler(responses), fixture.ConnectionString, schema)
                    .ImportConfigurationAsync(ApplyRequest(catalog));

                var step = result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads");
                step.Outcome.Should().Be("manual-review");
                step.Message.Should().Contain("does not list: objectid");
            });
        }

        private async Task RunInSchemaAsync(Func<string, Task> test)
        {
            var schema = await fixture.CreateIsolatedSchemaAsync("GsColumns");
            try
            {
                await test(schema);
            }
            finally
            {
                await DeleteImportAsync(schema);
                await fixture.DropSchemaAsync(schema);
            }
        }

        private async Task<MigrationApplyExecutionStepResult> ImportRoadsAsync(string schema, string extraAttributes, string table = "roads")
        {
            var catalog = WithRoadsFeatureType(WithDataStoreSchema(LoadFixture("CatalogApplySlice"), schema), table, extraAttributes);
            var result = await DatabaseIntegration.CreateServiceForFixture(new FixtureHttpHandler(catalog.Responses), fixture.ConnectionString, schema)
                .ImportConfigurationAsync(ApplyRequest(catalog));
            return result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads");
        }

        private static FixtureScenario WithRoadsFeatureType(FixtureScenario catalog, string table, string extraAttributes = "")
            => catalog with
            {
                Responses = new Dictionary<string, string>(catalog.Responses, StringComparer.Ordinal)
                {
                    ["/geoserver/rest/workspaces/ops/datastores/pg/featuretypes/roads.json"] =
                        $$"""{ "featureType": { "name": "roads", "nativeName": "{{table}}", "attributes": { "attribute": [{{extraAttributes}}{ "name": "road_name" }, { "name": "geom", "binding": "org.locationtech.jts.geom.LineString" }] } } }"""
                }
            };

        private async Task<long> ScalarAsync(string schema, string sql)
        {
            await using var connection = await fixture.GetConnectionAsync(schema);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return (long)(await command.ExecuteScalarAsync())!;
        }

        private Task DeleteImportAsync(string schema)
            => fixture.ApplyGlobalSeedSqlAsync($"""
                DO $$
                DECLARE copied text;
                BEGIN
                    FOR copied IN SELECT target_table FROM honua.migration_feature_copies WHERE source_schema = '{schema}' LOOP
                        EXECUTE format('DROP TABLE IF EXISTS honua_data.%I', copied);
                    END LOOP;
                    DELETE FROM honua.migration_feature_copies WHERE source_schema = '{schema}';
                    DELETE FROM honua.migration_data_sources WHERE source_id = 'datastore:ops:pg';
                END $$;
                """);

        private async Task ExecuteAsync(string schema, string sql)
        {
            await using var connection = await fixture.GetConnectionAsync(schema);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }
}
