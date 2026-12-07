// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

// A layer shared by two services is enabled and disabled per service: one service's change
// never takes the layer down, or brings it back, in the other.
public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    private const int SharedStorageLayerId = 101;

    private static readonly DateTimeOffset _lifecycleTime =
        DateTimeOffset.Parse("2026-12-06T20:00:00Z", CultureInfo.InvariantCulture);

    private static readonly MetadataV2Status _activeReady = new()
    {
        Lifecycle = MetadataV2LifecycleStatus.Active,
        State = MetadataV2OperationalState.Ready,
    };

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_DisableInOneService_LeavesSharingServiceActive()
    {
        var disabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateSharedLayerGraph(), DisableIn("alpha"), _lifecycleTime);

        LifecycleOf(disabled, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(disabled, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Active);
        disabled.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        disabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        PostgreSqlLayerPublishingService.IsStorageLayerLive(disabled, SharedStorageLayerId, DisableIn("alpha"))
            .Should().BeTrue();
    }

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_DisableInEveryService_RetiresBindingAndResource()
    {
        var alphaDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateSharedLayerGraph(), DisableIn("alpha"), _lifecycleTime);
        var bothDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            alphaDisabled, DisableIn("beta"), _lifecycleTime);

        bothDisabled.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        bothDisabled.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        bothDisabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        PostgreSqlLayerPublishingService.IsStorageLayerLive(bothDisabled, SharedStorageLayerId, DisableIn("beta"))
            .Should().BeFalse();
    }

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_ServiceWithoutThePublication_LeavesGraphUnchanged()
    {
        var graph = CreateSharedLayerGraph();

        var updated = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph, DisableIn("gamma"), _lifecycleTime);

        updated.Should().BeSameAs(graph);
    }

    [UnitTest]
    public void BuildLinkedLayerMetadataV2Graph_LinkDisabledIntoSecondService_LeavesFirstServiceActive()
    {
        var graph = CreateSharedLayerGraph();
        graph = graph with
        {
            Publications = graph.Publications.Where(publication => publication.Metadata.Id == "pub-alpha").ToArray(),
            Services = graph.Services.Select(service => service with
            {
                PublicationIds = service.PublicationIds.Where(id => id == "pub-alpha").ToArray()
            }).ToArray()
        };

        var linked = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph, "beta", SharedStorageLayerId, "Shared layer", 4326, _lifecycleTime, enabled: false);

        LifecycleOf(linked, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Active);
        LinkedPublication(linked, "beta").Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        linked.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        linked.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
    }

    [UnitTest]
    public void BuildLinkedLayerMetadataV2Graph_LinkEnabledIntoSecondService_KeepsFirstServiceDisabled()
    {
        var graph = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateSharedLayerGraph(), DisableIn("alpha"), _lifecycleTime);

        var linked = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph, "beta", SharedStorageLayerId, "Shared layer", 4326, _lifecycleTime, enabled: true);

        LifecycleOf(linked, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(linked, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Active);
    }

    [UnitTest]
    public void HydrateSourceGovernance_ReportsEnablementOfTheRequestedService()
    {
        var graph = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateSharedLayerGraph(), DisableIn("alpha"), _lifecycleTime);
        var storageWideEnabled = new PublishedLayerSummary
        {
            StorageLayerId = SharedStorageLayerId,
            ServiceLayerIndex = 4,
            LayerName = "Shared layer",
            Schema = "public",
            Table = "shared",
            GeometryType = "Point",
            ServiceName = "alpha",
            Enabled = true
        };

        var alpha = PostgreSqlLayerPublishingService.HydrateSourceGovernance(storageWideEnabled, graph, "alpha");
        var beta = PostgreSqlLayerPublishingService.HydrateSourceGovernance(storageWideEnabled, graph, "beta");

        alpha.Enabled.Should().BeFalse();
        alpha.ServiceLayerIndex.Should().Be(SharedStorageLayerId);
        beta.Enabled.Should().BeTrue();
    }

    private static PostgreSqlLayerPublishingService.LayerLifecycleChange DisableIn(string serviceName)
        => new() { LayerIds = [SharedStorageLayerId], Enabled = false, ServiceName = serviceName };

    private static MetadataV2LifecycleStatus LifecycleOf(MetadataV2Graph graph, string publicationId)
        => graph.Publications.Single(publication => publication.Metadata.Id == publicationId).Status.Lifecycle;

    private static MetadataV2Graph RetireSharedLayerEverywhere(MetadataV2Graph graph)
    {
        var retired = _activeReady with { Lifecycle = MetadataV2LifecycleStatus.Retired };
        return graph with
        {
            Resources = graph.Resources.Select(resource => resource with { Status = retired }).ToArray(),
            Publications = graph.Publications.Select(publication => publication with { Status = retired }).ToArray(),
        };
    }

    // Services alpha and beta both publish storage layer 101 through one binding and one resource.
    private static MetadataV2Graph CreateSharedLayerGraph()
        => new()
        {
            Revision = 3,
            Services = [CreateSharedLayerService("alpha"), CreateSharedLayerService("beta")],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-shared" },
                    StorageBindingIds = ["binding-shared"],
                    PrimaryStorageBindingId = "binding-shared",
                    Status = _activeReady,
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-shared" },
                    ResourceId = "resource-shared",
                    StorageLayerId = SharedStorageLayerId,
                    Status = _activeReady,
                },
            ],
            Publications =
            [
                CreateSharedLayerPublication("alpha") with { IsPrimary = true },
                CreateSharedLayerPublication("beta"),
            ],
        };

    private static MetadataV2Service CreateSharedLayerService(string name)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-" + name, Name = name },
            ServiceType = MetadataV2ServiceType.EsriFeatureService,
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = ["pub-" + name],
        };

    private static MetadataV2Layer CreateSharedLayerPublication(string serviceName)
        => CreatePublication("pub-" + serviceName, "service-" + serviceName, "resource-shared", "binding-shared",
            SharedStorageLayerId, MetadataV2LayerType.EsriFeatureLayer) with
        { Status = _activeReady };
}
