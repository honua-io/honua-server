// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    private const string LayerTransactionSql = "SELECT xmin::text FROM honua.layers WHERE layer_id = @layerId";

    [IntegrationTest]
    public async Task SetLayerStatusAsync_DraftThenActive_MovesTheEnabledFlagAndEveryServiceExtentWithTheGraph()
    {
        var (publisher, graphStore) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        await publisher.LinkExistingLayerToServiceAsync(ConnectionString(), layerId, _otherServiceName, enabled: true);
        var resourceId = await PublishedResourceIdAsync(graphStore, layerId);

        (await publisher.SetLayerStatusAsync(Lifecycle(resourceId, MetadataV2LifecycleStatus.Draft))).Should().BeTrue();

        (await CatalogTransactionAsync()).Should().Be(await LayerTransactionAsync(LayerTransactionSql, layerId));
        (await IsLayerEnabledAsync(layerId)).Should().BeFalse();
        (await CountServicesWithExtentAsync()).Should().Be(0);

        (await publisher.SetLayerStatusAsync(Lifecycle(resourceId, MetadataV2LifecycleStatus.Active))).Should().BeTrue();

        (await IsLayerEnabledAsync(layerId)).Should().BeTrue();
        (await CountServicesWithExtentAsync()).Should().Be(2);
    }

    [IntegrationTest]
    public async Task SetLayerStatusAsync_WhenTheCommitFails_LeavesTheGraphAndTheEnabledFlagUnchanged()
    {
        var (publisher, graphStore) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest())).StorageLayerId;
        var resourceId = await PublishedResourceIdAsync(graphStore, layerId);
        var catalogBefore = await CatalogTransactionAsync();
        var trigger = $"reject_status_{Guid.NewGuid():N}";
        await fixture.ApplyGlobalSeedSqlAsync($"""
            CREATE FUNCTION honua.{trigger}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'commit rejected after the metadata graph was written';
            END;
            $$;
            CREATE CONSTRAINT TRIGGER {trigger} AFTER UPDATE ON honua.layers
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW.table_schema = '{_schema}')
                EXECUTE FUNCTION honua.{trigger}();
            """, _ => { });
        try
        {
            var act = () => publisher.SetLayerStatusAsync(Lifecycle(resourceId, MetadataV2LifecycleStatus.Draft));

            await act.Should().ThrowAsync<PostgresException>()
                .Where(exception => exception.MessageText.Contains("commit rejected", StringComparison.Ordinal));
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"""
                DROP TRIGGER {trigger} ON honua.layers;
                DROP FUNCTION honua.{trigger}();
                """, _ => { });
        }

        (await CatalogTransactionAsync()).Should().Be(catalogBefore);
        (await IsLayerEnabledAsync(layerId)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task SetLayerStatusAsync_UnknownResource_ChangesNothing()
    {
        var (publisher, _) = CreatePublisher();
        await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());
        var catalogBefore = await CatalogTransactionAsync();

        (await publisher.SetLayerStatusAsync(Lifecycle("missing", MetadataV2LifecycleStatus.Draft))).Should().BeFalse();

        (await CatalogTransactionAsync()).Should().Be(catalogBefore);
    }

    private static LayerStatusChange Lifecycle(string resourceId, MetadataV2LifecycleStatus lifecycle)
        => new() { ResourceId = resourceId, Lifecycle = lifecycle };

    private static async Task<string> PublishedResourceIdAsync(PostgresMetadataV2GraphStore graphStore, int layerId)
        => (await graphStore.GetCurrentAsync()).Index.ResourcesByStorageLayerId[layerId].Metadata.Id;

    private async Task<bool> IsLayerEnabledAsync(int layerId)
        => await LayerTransactionAsync("SELECT enabled::text FROM honua.layers WHERE layer_id = @layerId", layerId) == "true";

    private Task<long> CountServicesWithExtentAsync()
        => ReadScalarLongAsync(
            "SELECT COUNT(service_extent) FROM honua.services WHERE service_name IN (@serviceName, @otherServiceName)",
            command =>
            {
                command.Parameters.AddWithValue("serviceName", _serviceName);
                command.Parameters.AddWithValue("otherServiceName", _otherServiceName);
            });
}
