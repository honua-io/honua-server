// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    [UnitTest]
    public void BuildLayerStatusMetadataV2Graph_DraftThenActive_KeepsTheLayerDisabledInTheServiceThatDisabledIt()
    {
        var disabledInAlpha = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateSharedLayerGraph(), DisableIn("alpha"), _lifecycleTime);

        var draft = WithLayerLifecycle(disabledInAlpha, MetadataV2LifecycleStatus.Draft);
        var active = WithLayerLifecycle(draft, MetadataV2LifecycleStatus.Active);

        LifecycleOf(draft, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(draft, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Draft);
        SharedBindingAndResourceLifecycles(draft).Should().AllBeEquivalentTo(MetadataV2LifecycleStatus.Draft);
        LifecycleOf(active, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(active, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Active);
        SharedBindingAndResourceLifecycles(active).Should().AllBeEquivalentTo(MetadataV2LifecycleStatus.Active);
    }

    [UnitTest]
    public void BuildLayerStatusMetadataV2Graph_RetiredThenActive_RestoresEveryService()
    {
        var retired = WithLayerLifecycle(CreateSharedLayerGraph(), MetadataV2LifecycleStatus.Retired);
        var active = WithLayerLifecycle(retired, MetadataV2LifecycleStatus.Active);

        retired.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        active.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active));
    }

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_DisableDraftInOneService_LeavesTheLayerDraft()
    {
        var draft = WithLayerLifecycle(CreateSharedLayerGraph(), MetadataV2LifecycleStatus.Draft);

        var updated = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            draft, DisableIn("alpha"), _lifecycleTime);

        LifecycleOf(updated, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Draft);
        SharedBindingAndResourceLifecycles(updated).Should().AllBeEquivalentTo(MetadataV2LifecycleStatus.Draft);
        PostgreSqlLayerPublishingService.IsStorageLayerLive(updated, SharedStorageLayerId, DisableIn("alpha"))
            .Should().BeFalse();
    }

    [UnitTest]
    public void BuildLayerStatusMetadataV2Graph_StateOnly_ChangesOnlyTheResource()
    {
        var graph = CreateSharedLayerGraph();

        var updated = PostgreSqlLayerPublishingService.BuildLayerStatusMetadataV2Graph(
            graph,
            new LayerStatusChange { ResourceId = "resource-shared", State = MetadataV2OperationalState.Degraded },
            _lifecycleTime);

        var status = updated.Resources.Should().ContainSingle().Which.Status;
        status.State.Should().Be(MetadataV2OperationalState.Degraded);
        status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        updated.Publications.Should().BeSameAs(graph.Publications);
        updated.StorageBindings.Should().BeSameAs(graph.StorageBindings);
    }

    private static MetadataV2Graph WithLayerLifecycle(MetadataV2Graph graph, MetadataV2LifecycleStatus lifecycle)
        => PostgreSqlLayerPublishingService.BuildLayerStatusMetadataV2Graph(
            graph, new LayerStatusChange { ResourceId = "resource-shared", Lifecycle = lifecycle }, _lifecycleTime);

    private static MetadataV2LifecycleStatus[] SharedBindingAndResourceLifecycles(MetadataV2Graph graph)
        => [graph.StorageBindings.Single().Status.Lifecycle, graph.Resources.Single().Status.Lifecycle];
}
