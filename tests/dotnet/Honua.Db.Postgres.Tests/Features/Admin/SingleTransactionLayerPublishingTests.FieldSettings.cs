// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Tests.Features.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task RefreshMaterializedFeaturesAsync_ColumnDroppedAndAddedAgain_KeepsTheFieldsSettings()
    {
        var layer = await PublishParcelsWithNameSettingsAsync(static graph => graph);

        await DropAndRestoreNameColumnAsync(layer);

        await AssertNameSettingsAsync(layer);
    }

    [IntegrationTest]
    public async Task RefreshMaterializedFeaturesAsync_AnImageSharesTheLayersStorageId_KeepsTheFieldsSettings()
    {
        var layer = await PublishParcelsWithNameSettingsAsync(WithImageOnTheSameStorageId);

        await DropAndRestoreNameColumnAsync(layer);

        await AssertNameSettingsAsync(layer);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_GeometryColumnThatRefusesNull_IsPublishedAsRequired()
        => (await PublishGeometryFieldAsync("SET NOT NULL")).Nullable.Should().BeFalse();

    [IntegrationTest]
    public async Task PublishLayerAsync_GeometryColumnThatAcceptsNull_IsPublishedAsNullable()
        => (await PublishGeometryFieldAsync("DROP NOT NULL")).Nullable.Should().BeTrue();

    private async Task<MetadataV2Field> PublishGeometryFieldAsync(string constraint)
    {
        await fixture.ExecuteAsync($"""ALTER TABLE "{_schema}".parcels ALTER COLUMN geom {constraint}""");
        var (publisher, graphStore) = CreatePublisher();

        await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());

        return (await graphStore.GetCurrentAsync()).Graph.Resources.Single().SchemaFields.Single(field => field.Name == "geom");
    }

    private sealed record ConfiguredParcels(PostgreSqlLayerPublishingService Publisher, PostgresMetadataV2GraphStore GraphStore)
    {
        public required int LayerId { get; init; }

        public required string ResourceId { get; init; }

        public required PostgresLayerFieldConfigurationStore FieldStore { get; init; }

        public async Task<IReadOnlyList<MetadataV2Field>> PublishedFieldsAsync()
            => (await GraphStore.GetCurrentAsync()).Graph.Resources
                .Single(resource => resource.Metadata.Id == ResourceId).SchemaFields;
    }

    private async Task<ConfiguredParcels> PublishParcelsWithNameSettingsAsync(Func<MetadataV2Graph, MetadataV2Graph> arrange)
    {
        var (publisher, graphStore) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        var snapshot = await graphStore.GetCurrentAsync();
        var parcels = snapshot.Graph.Resources.Single();
        var configured = parcels with
        {
            SchemaFields = [.. parcels.SchemaFields.Select(field => field.Name == "name"
                ? field with { Alias = "Owner", Hidden = true }
                : field)]
        };
        await graphStore.SaveAsync(arrange(snapshot.Graph with { Resources = [configured] }), snapshot.Etag);
        var fieldStore = new PostgresLayerFieldConfigurationStore(
            new PostgresRasterMapRendererTests.FixtureConnectionProvider(fixture.DataSource), "honua");
        await fieldStore.UpdateFieldConfigurationsAsync(layerId, [new LayerFieldConfigurationUpdate("name", "Owner", null, true)]);
        return new ConfiguredParcels(publisher, graphStore)
        {
            LayerId = layerId,
            ResourceId = parcels.Metadata.Id,
            FieldStore = fieldStore
        };
    }

    private static MetadataV2Graph WithImageOnTheSameStorageId(MetadataV2Graph graph)
    {
        var parcels = graph.Resources.Single();
        var binding = graph.StorageBindings.Single();
        var image = parcels with
        {
            Metadata = parcels.Metadata with { Id = "image-of-parcels" },
            Type = MetadataV2ObjectType.RasterDataset,
            StorageBindingIds = ["image-storage"],
            PrimaryStorageBindingId = "image-storage",
            SchemaFields = [],
            Spatial = null,
            Display = null
        };
        var imageBinding = binding with
        {
            Metadata = binding.Metadata with { Id = "image-storage" },
            ResourceId = image.Metadata.Id
        };
        return graph with { Resources = [image, parcels], StorageBindings = [imageBinding, binding] };
    }

    private async Task DropAndRestoreNameColumnAsync(ConfiguredParcels layer)
    {
        var request = new SourceLayerRefreshRequest(ConnectionString(), layer.LayerId, null);
        await fixture.ExecuteAsync($"""ALTER TABLE "{_schema}".parcels DROP COLUMN name""");
        await layer.Publisher.RefreshMaterializedFeaturesAsync(request);
        (await layer.PublishedFieldsAsync()).Should().NotContain(field => field.Name == "name");

        await fixture.ExecuteAsync($"""ALTER TABLE "{_schema}".parcels ADD COLUMN name text, ADD COLUMN zoning text""");
        await layer.Publisher.RefreshMaterializedFeaturesAsync(request with { ColumnsToPublish = ["name", "zoning"] });
    }

    private static async Task AssertNameSettingsAsync(ConfiguredParcels layer)
    {
        var fields = await layer.PublishedFieldsAsync();
        fields.Single(field => field.Name == "name").Should().Match<MetadataV2Field>(field => field.Hidden && field.Alias == "Owner");
        fields.Single(field => field.Name == "zoning").Hidden.Should().BeFalse();
        (await layer.FieldStore.GetFieldConfigurationsAsync(layer.LayerId)).Single(field => field.Name == "name")
            .Should().Be(new LayerFieldConfiguration("name", "Owner", null, true));
    }
}
