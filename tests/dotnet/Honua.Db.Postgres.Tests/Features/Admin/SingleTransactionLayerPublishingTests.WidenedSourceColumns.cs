// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task RefreshMaterializedFeaturesAsync_AliasedColumnAndMaterializedViewWidened_UpdatesPublishedFieldTypes()
    {
        await fixture.ExecuteAsync($"""
            CREATE TABLE "{_schema}".aliased_counts (
                id integer PRIMARY KEY,
                "pop-2020" integer NOT NULL,
                geom geometry(Point, 4326)
            );
            INSERT INTO "{_schema}".aliased_counts VALUES (1, 42, ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));

            CREATE TABLE "{_schema}".mv_source (
                id integer PRIMARY KEY,
                metric integer NOT NULL,
                geom geometry(Point, 4326)
            );
            INSERT INTO "{_schema}".mv_source VALUES (1, 10, ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));
            CREATE MATERIALIZED VIEW "{_schema}".mv_counts AS
                SELECT id, metric, geom FROM "{_schema}".mv_source;
            CREATE UNIQUE INDEX mv_counts_id_uidx ON "{_schema}".mv_counts (id);
            """);

        var (publisher, graphStore) = CreatePublisher();
        var aliasedLayer = await publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = "aliased_counts",
            LayerName = "Aliased Counts",
            ServiceName = _serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        });
        var mvLayer = await publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = "mv_counts",
            LayerName = "MV Counts",
            ServiceName = _otherServiceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        });

        await fixture.ExecuteAsync($"""
            ALTER TABLE "{_schema}".aliased_counts ALTER COLUMN "pop-2020" TYPE bigint;
            DROP MATERIALIZED VIEW "{_schema}".mv_counts;
            CREATE MATERIALIZED VIEW "{_schema}".mv_counts AS
                SELECT id, metric::double precision AS metric, geom FROM "{_schema}".mv_source;
            CREATE UNIQUE INDEX mv_counts_id_uidx ON "{_schema}".mv_counts (id);
            """);

        await publisher.RefreshMaterializedFeaturesAsync(ConnectionString(), aliasedLayer.StorageLayerId);
        await publisher.RefreshMaterializedFeaturesAsync(ConnectionString(), mvLayer.StorageLayerId);

        var aliasedFieldType = await ReadScalarStringAsync(
            "SELECT field_type FROM honua.layer_fields WHERE layer_id = @layerId AND field_name = 'pop_2020'",
            command => command.Parameters.AddWithValue("layerId", aliasedLayer.StorageLayerId));
        var mvFieldType = await ReadScalarStringAsync(
            "SELECT field_type FROM honua.layer_fields WHERE layer_id = @layerId AND field_name = 'metric'",
            command => command.Parameters.AddWithValue("layerId", mvLayer.StorageLayerId));

        aliasedFieldType.Should().Be(nameof(MetadataV2FieldType.BigInteger));
        mvFieldType.Should().Be(nameof(MetadataV2FieldType.Double));

        var graph = (await graphStore.GetCurrentAsync()).Graph;
        var aliasedResource = graph.Resources.Single(r =>
            graph.StorageBindings.Any(b => b.ResourceId == r.Metadata.Id && b.StorageLayerId == aliasedLayer.StorageLayerId));
        var mvResource = graph.Resources.Single(r =>
            graph.StorageBindings.Any(b => b.ResourceId == r.Metadata.Id && b.StorageLayerId == mvLayer.StorageLayerId));
        aliasedResource.SchemaFields.Single(f => f.Name == "pop_2020").Type.Should().Be(MetadataV2FieldType.BigInteger);
        mvResource.SchemaFields.Single(f => f.Name == "metric").Type.Should().Be(MetadataV2FieldType.Double);
    }
}
