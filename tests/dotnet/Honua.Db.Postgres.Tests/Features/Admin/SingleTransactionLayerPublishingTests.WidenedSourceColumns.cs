// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task RefreshMaterializedFeaturesAsync_AliasedColumnAndMaterializedViewWidened_UpdatesPublishedFieldTypes()
    {
        await SeedAliasedAndMaterializedViewSourcesAsync();
        var (publisher, graphStore) = CreatePublisher();
        var aliasedLayer = await publisher.PublishLayerAsync(ConnectionString(), BuildPointLayerRequest("aliased_counts", "Aliased Counts", _serviceName));
        var mvLayer = await publisher.PublishLayerAsync(ConnectionString(), BuildPointLayerRequest("mv_counts", "MV Counts", _otherServiceName));

        await WidenAliasedAndMaterializedViewSourcesAsync();
        await publisher.RefreshMaterializedFeaturesAsync(ConnectionString(), aliasedLayer.StorageLayerId);
        await publisher.RefreshMaterializedFeaturesAsync(ConnectionString(), mvLayer.StorageLayerId);

        await AssertPublishedFieldTypeAsync(graphStore, aliasedLayer.StorageLayerId, ("pop_2020", MetadataV2FieldType.BigInteger));
        await AssertPublishedFieldTypeAsync(graphStore, mvLayer.StorageLayerId, ("metric", MetadataV2FieldType.Double));
    }

    private Task SeedAliasedAndMaterializedViewSourcesAsync()
        => fixture.ExecuteAsync($"""
            CREATE TABLE "{_schema}".aliased_counts (id integer PRIMARY KEY, "pop-2020" integer NOT NULL, geom geometry(Point, 4326));
            INSERT INTO "{_schema}".aliased_counts VALUES (1, 42, ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));
            CREATE TABLE "{_schema}".mv_source (id integer PRIMARY KEY, metric integer NOT NULL, geom geometry(Point, 4326));
            INSERT INTO "{_schema}".mv_source VALUES (1, 10, ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));
            CREATE MATERIALIZED VIEW "{_schema}".mv_counts AS SELECT id, metric, geom FROM "{_schema}".mv_source;
            CREATE UNIQUE INDEX mv_counts_id_uidx ON "{_schema}".mv_counts (id);
            """);

    private Task WidenAliasedAndMaterializedViewSourcesAsync()
        => fixture.ExecuteAsync($"""
            ALTER TABLE "{_schema}".aliased_counts ALTER COLUMN "pop-2020" TYPE bigint;
            DROP MATERIALIZED VIEW "{_schema}".mv_counts;
            CREATE MATERIALIZED VIEW "{_schema}".mv_counts AS SELECT id, metric::double precision AS metric, geom FROM "{_schema}".mv_source;
            CREATE UNIQUE INDEX mv_counts_id_uidx ON "{_schema}".mv_counts (id);
            """);

    private LayerPublishRequest BuildPointLayerRequest(string table, string layerName, string serviceName)
        => new()
        {
            Schema = _schema,
            Table = table,
            LayerName = layerName,
            ServiceName = serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        };

    private async Task AssertPublishedFieldTypeAsync(
        PostgresMetadataV2GraphStore graphStore, int layerId, (string FieldName, MetadataV2FieldType ExpectedType) expected)
    {
        var fieldType = await ReadScalarStringAsync(
            "SELECT field_type FROM honua.layer_fields WHERE layer_id = @layerId AND field_name = @fieldName",
            command =>
            {
                command.Parameters.AddWithValue("layerId", layerId);
                command.Parameters.AddWithValue("fieldName", expected.FieldName);
            });
        fieldType.Should().Be(expected.ExpectedType.ToString());

        var graph = (await graphStore.GetCurrentAsync()).Graph;
        var resource = graph.Resources.Single(r =>
            graph.StorageBindings.Any(b => b.ResourceId == r.Metadata.Id && b.StorageLayerId == layerId));
        resource.SchemaFields.Single(f => f.Name == expected.FieldName).Type.Should().Be(expected.ExpectedType);
    }
}
