// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceDataSourceApplyTests
{
    public sealed partial class DatabaseIntegration
    {
        [IntegrationTest]
        public async Task ImportConfigurationAsync_PublishCommitsButItsAcknowledgementIsLost_KeepsThePublishedTable()
        {
            var schemaName = await fixture.CreateIsolatedSchemaAsync("DsLostAck");
            var publishedTable = string.Empty;
            try
            {
                await SetUpSourceRoadsTableAsync(schemaName);
                var catalog = WithDataStoreSchema(LoadFixture("CatalogApplySlice"), schemaName);
                var publisher = Substitute.For<ILayerPublishingService>();
                publisher.PublishLayerAsync(Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>())
                    .Returns(call => CommitLayerThenLoseAcknowledgementAsync(call.Arg<LayerPublishRequest>()));

                var result = await CreateServiceForFixture(
                        new FixtureHttpHandler(catalog.Responses), fixture.ConnectionString, publisher)
                    .ImportConfigurationAsync(ApplyRequest(catalog));

                result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads")
                    .Outcome.Should().Be("failed");
                publishedTable.Should().NotBeEmpty();
                (await CountPublishedRowsAsync(publishedTable)).Should().Be(3);
            }
            finally
            {
                await DeletePublishedImportAsync(schemaName, publishedTable);
                await fixture.DropSchemaAsync(schemaName);
            }

            async Task<PublishedLayerSummary> CommitLayerThenLoseAcknowledgementAsync(LayerPublishRequest request)
            {
                publishedTable = request.Table;
                await fixture.ApplyGlobalSeedSqlAsync($"""
                    INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column)
                    SELECT COALESCE(max(layer_id), 0) + 100000, 'roads', '{request.Schema}', '{request.Table}', 'LineString', 4326, 4326, 'objectid'
                    FROM honua.layers;
                    """);
                throw new FeatureEditCommitOutcomeUnknownException(new IOException("The connection closed before the commit reply."));
            }
        }

        private Task DeletePublishedImportAsync(string sourceSchema, string publishedTable)
            => fixture.ApplyGlobalSeedSqlAsync($"""
                DELETE FROM honua.layers WHERE table_schema = 'honua_data' AND table_name = '{publishedTable}';
                DELETE FROM honua.migration_feature_copies WHERE source_schema = '{sourceSchema}';
                DELETE FROM honua.migration_data_sources WHERE source_id = 'datastore:ops:pg';
                DROP TABLE IF EXISTS honua_data."{(publishedTable.Length == 0 ? "never_published" : publishedTable)}";
                """);

        private async Task<long> CountPublishedRowsAsync(string table)
        {
            await using var command = fixture.DataSource.CreateCommand($"SELECT count(*) FROM honua_data.\"{table}\"");
            return (long)(await command.ExecuteScalarAsync())!;
        }
    }
}
