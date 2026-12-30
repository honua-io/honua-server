// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_RowsInAnotherFeaturesSchema_AreRemovedThereAndNowhereElse()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = await SeedCopiedRowsAsync(rowCount: 1);
        await CreateFeaturesTableInTestSchemaAsync();
        await ExecuteForLayerAsync(
            $"INSERT INTO \"{_schema}\".features SELECT * FROM honua.features WHERE layer_id = @layerId", layerId);
        await RecordCopyAsync(layerId, WellAbandoned, new() { FeaturesSchema = _schema });

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountRowsInTestSchemaAsync()).Should().Be(0);
        (await CountFeatureRowsAsync(layerId)).Should().Be(1);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_RequestSchemaHasItsOwnFeaturesTable_RecordsThatSchemaForItsCopy()
    {
        await CreateFeaturesTableInTestSchemaAsync();
        var requestSchema = Substitute.For<ISchemaContext>();
        requestSchema.CurrentSchema.Returns(_schema);
        var publisher = CreatePublisher(CreatePublisher().GraphStore, schemaContext: requestSchema);
        await using var publish = await PublishHeldBeforeCatalogAsync(publisher);

        (await ReadScalarStringAsync(
            "SELECT features_schema FROM honua.unpublished_layer_copies WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", publish.LayerId))).Should().Be(_schema);
        (await CountRowsInTestSchemaAsync()).Should().Be(2);
        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(0);
        await publish.ReleaseAsync();
        await publish.Completion;
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_MoreRowsThanTheBatchSize_DeletesThemInSeparateStatements()
    {
        var publisher = CreatePublisher(CreatePublisher().GraphStore, new LayerPublishingOptions { FeatureCleanupBatchSize = 2 });
        var layerId = NewSeededLayerId();
        await CreateFeaturesTableInTestSchemaAsync();
        await ExecuteForLayerAsync($"""
            INSERT INTO "{_schema}".features (layer_id, geometry, attributes)
            SELECT {layerId}, ST_SetSRID(ST_MakePoint(-157.85, 21.30), 4326), jsonb_build_object() FROM generate_series(1, 5);
            CREATE TABLE "{_schema}".deleted_batches (rows integer);
            CREATE FUNCTION "{_schema}".record_batch() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN INSERT INTO "{_schema}".deleted_batches SELECT COUNT(*) FROM removed; RETURN NULL; END $$;
            CREATE TRIGGER record_batch AFTER DELETE ON "{_schema}".features
                REFERENCING OLD TABLE AS removed FOR EACH STATEMENT EXECUTE FUNCTION "{_schema}".record_batch();
            """, layerId);
        await RecordCopyAsync(layerId, WellAbandoned, new() { FeaturesSchema = _schema });

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await ReadScalarStringAsync(
            $"SELECT string_agg(rows::text, ',' ORDER BY rows DESC) FROM \"{_schema}\".deleted_batches", _ => { }))
            .Should().Be("2,2,1");
    }

    private Task CreateFeaturesTableInTestSchemaAsync()
        => fixture.ExecuteAsync($"CREATE TABLE \"{_schema}\".features (LIKE honua.features INCLUDING DEFAULTS INCLUDING IDENTITY)");

    private Task<long> CountRowsInTestSchemaAsync()
        => ReadScalarLongAsync($"SELECT COUNT(*) FROM \"{_schema}\".features", _ => { });
}
