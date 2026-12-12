// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task PublicationScope_TargetServiceChanged_RejectsWithoutPublishing()
    {
        await UseServerFeatureStoreConnectionAsync();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var request = ScopePinnedPublication(graph);
        var changed = WithTargetService(graph);
        _publishingFixture.SetGraph(changed);

        var publish = () => PublishRevisionPinnedAsync(request);

        (await publish.Should().ThrowAsync<LayerPublishingException>()).Which.ErrorKind
            .Should().Be(LayerPublishingErrorKind.Conflict);
        (await GetPublishedLayerRowCountAsync()).Should().Be(0);
        _fixture.GetCurrentV2GraphSnapshot().Graph.Should().BeEquivalentTo(changed);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task PublicationScope_UnrelatedCatalogChange_Publishes()
    {
        await UseServerFeatureStoreConnectionAsync();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var request = ScopePinnedPublication(graph);
        _publishingFixture.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Folders = [.. graph.Folders, new() { Metadata = new() { Id = "folder-unrelated", Name = "Unrelated" } }],
        });

        _layerId = (await PublishRevisionPinnedAsync(request)).StorageLayerId;

        (await GetPublishedLayerRowCountAsync()).Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData("matching")]
    [InlineData("unpinned")]
    [Operation(Operations.ContractTesting)]
    public async Task PublicationScope_CurrentOrUnpinned_Publishes(string mode)
    {
        await UseServerFeatureStoreConnectionAsync();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var request = mode == "matching" ? ScopePinnedPublication(graph) : ScopePinnedPublication(null);

        _layerId = (await PublishRevisionPinnedAsync(request)).StorageLayerId;

        (await GetPublishedLayerRowCountAsync()).Should().Be(1);
        // A direct service publish does not refresh the fixture's cached snapshot; read the persisted graph.
        using var scope = _fixture.Services.CreateScope();
        var persisted = await scope.ServiceProvider
            .GetRequiredService<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphStore>().GetCurrentAsync();
        persisted.Graph.Revision.Should().Be(graph.Revision + 1);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task PublicationScope_TargetChangedDuringMaterialization_RejectsWithoutPublishing()
    {
        await UseServerFeatureStoreConnectionAsync();
        await InsertPostGisFeatureAsync("Second feature", 200, 2, 2);
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var changed = WithTargetService(graph);
        var mutation = new ConcurrentPublicationMutation(() =>
        {
            _publishingFixture.SetGraph(changed);
        });
        using var progress = LayerSnapshotProgressScope.Begin(mutation);
        var publish = () => PublishRevisionPinnedAsync(ScopePinnedPublication(graph));

        (await publish.Should().ThrowAsync<LayerPublishingException>()).Which.ErrorKind
            .Should().Be(LayerPublishingErrorKind.Conflict);
        mutation.Completed.Should().BeTrue();
        (await GetPublishedLayerRowCountAsync()).Should().Be(0);
        _fixture.GetCurrentV2GraphSnapshot().Graph.Should().BeEquivalentTo(changed);
    }

    private Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph WithTargetService(
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph graph) => graph with
        {
            Revision = graph.Revision + 1,
            Services = [.. graph.Services, new() { Metadata = new() { Id = $"svc-{_serviceName}", Name = _serviceName } }],
        };

    private sealed class ConcurrentPublicationMutation(Action mutate) : ILayerSnapshotProgress
    {
        internal bool Completed { get; private set; }

        public Task ReportAsync(long rowsMaterialized, long rowsTotal, CancellationToken cancellationToken)
        {
            if (!Completed)
            {
                mutate();
                Completed = true;
            }
            return Task.CompletedTask;
        }
    }

    private LayerPublishRequest ScopePinnedPublication(Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph? pinnedGraph) => new()
    {
        Schema = _schema,
        Table = _tableName,
        LayerName = $"Layer {_tableName}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNamePopulationFields,
        ConnectionId = _connectionId,
        StorageMode = LayerStorageMode.Managed,
        ExpectedPublicationScope = pinnedGraph is null
            ? null
            : LayerPublicationScope.Fingerprint(pinnedGraph, new LayerPublicationTarget(_serviceName, null)),
    };

    private async Task<PublishedLayerSummary> PublishRevisionPinnedAsync(
        LayerPublishRequest request, Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphStore? graphStore = null)
    {
        using var scope = _fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var connectionString = await services.GetRequiredService<ISecureConnectionResolver>()
            .ResolveConnectionStringAsync(_connectionId);
        // The fixture's schema context already resolves to its current test schema.
        var publisher = graphStore is null
            ? services.GetRequiredService<ILayerPublishingService>()
            : CreateRevisionPublisher(services, graphStore);
        return await publisher.PublishLayerAsync(connectionString, request);
    }
}
