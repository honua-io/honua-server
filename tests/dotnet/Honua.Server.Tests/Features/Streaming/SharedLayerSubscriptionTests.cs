// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Streaming;

// Two services publish one storage layer: an edit made through either changes the rows both serve.
public sealed class SharedLayerSubscriptionTests
{
    private const int SharedLayerId = 17;

    [UnitTheory]
    [InlineData("roads-edit", "update")]
    [InlineData("roads-edit", "delete")]
    [InlineData("Roads Edit", "update")]
    public async Task ServiceScopedSubscription_EditThroughAnotherService_IsDelivered(string editedService, string operation)
    {
        var filter = await CreateSubscriptionAsync("roads-view");
        var edit = CreateEdit(editedService, operation);

        filter.Matches(edit, null, null).Should().BeTrue();
        filter.RejectedByRoutability(edit).Should().BeFalse();
        var delivered = filter.PrepareDelivery(filter.Project(edit));

        delivered.Should().NotBeNull();
        delivered!.ServiceId.Should().Be("roads-view", "the subscriber may not be allowed to see the other service");
        delivered.Attributes.Should().NotContainKey("owner", "the subscribed service's field mask applies");
    }

    [UnitTest]
    public async Task ServiceScopedSubscription_EditThroughSubscribedServiceName_KeepsTheNameOnTheEvent()
    {
        var filter = await CreateSubscriptionAsync("roads-view");
        var edit = CreateEdit("Roads View", "update");

        filter.Matches(edit, null, null).Should().BeTrue();
        filter.Project(edit).ServiceId.Should().Be("Roads View");
    }

    [UnitTest]
    public async Task ServiceScopedSubscription_ServiceDoesNotPublishTheLayer_IsNotDelivered()
    {
        var filter = await CreateSubscriptionAsync("parcels");
        var edit = CreateEdit("roads-edit", "update");

        filter.Matches(edit, null, null).Should().BeFalse();
        filter.RejectedByRoutability(edit).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("roads-edit-layer", null)]
    [InlineData("connected-layer", SharedLayerId)]
    [InlineData(null, SharedLayerId)]
    public async Task LayerOutsideChangeLog_ConnectedTableSharesTheLayerId_IsDecidedByTheSubscribedPublication(
        string? publicationId,
        int? expectedLayerId)
    {
        var graph = CreateGraph();
        var snapshot = await new TestMetadataV2GraphProvider(graph with
        {
            StorageBindings = [.. graph.StorageBindings.Select(binding => binding.Metadata.Id == "parcels-storage"
                ? binding with { StorageLayerId = SharedLayerId, ConnectionId = "connected-database" }
                : binding)]
        }).GetCurrentAsync();

        var layerId = StreamSubscriptionFilter.FindLayerOutsideChangeLog(
            snapshot, [SharedLayerId], publicationId is null ? null : [publicationId]);

        layerId.Should().Be(expectedLayerId);
    }

    private static async Task<StreamSubscriptionFilter> CreateSubscriptionAsync(string serviceId)
    {
        var snapshot = await new TestMetadataV2GraphProvider(CreateGraph()).GetCurrentAsync();
        var guard = new FeatureStreamRoutabilityGuard();
        guard.Update(guard.BeginRefresh(), snapshot);
        var policy = new StreamLayerReadPolicy([], new HashSet<string>(["owner"], StringComparer.OrdinalIgnoreCase));
        var security = new StreamSubscriberSecurity(
            snapshot.Graph.Services.Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal),
            new Dictionary<(string, int), StreamLayerReadPolicy> { [(serviceId, SharedLayerId)] = policy },
            new Dictionary<(string, int), StreamLayerReadPolicy> { [("ROADS VIEW", SharedLayerId)] = policy });
        return new StreamSubscriptionFilter(
            serviceId: serviceId,
            serviceIdIsExact: true,
            resolvedServiceId: serviceId,
            routabilityGuard: guard,
            subscriberSecurity: security);
    }

    private static FeatureStreamEnvelope CreateEdit(string serviceId, string operation) => new()
    {
        EventId = "shared-layer-edit",
        Cursor = 42,
        Timestamp = DateTimeOffset.UtcNow,
        ServiceId = serviceId,
        LayerId = SharedLayerId,
        ObjectId = 3,
        Operation = operation,
        Protocol = "FeatureServer",
        RequestId = "request",
        Attributes = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonSerializer.SerializeToElement("Main Street"),
            ["owner"] = JsonSerializer.SerializeToElement("private")
        }
    };

    private static MetadataV2Graph CreateGraph() => new TestMetadataV2GraphBuilder()
        .AddResource("roads-data", "Roads")
        .AddStorageBinding("roads-storage", "roads-data", "test.layers.roads", storageLayerId: SharedLayerId)
        .AddResource("parcels-data", "Parcels")
        .AddStorageBinding("parcels-storage", "parcels-data", "test.layers.parcels", storageLayerId: 18)
        .AddService("roads-edit", "Roads Edit")
        .AddService("roads-view", "Roads View")
        .AddService("parcels", "Parcels")
        .AddPublication("roads-edit-layer", "roads-edit", "roads-data", layerIndex: 0, storageBindingId: "roads-storage", isPrimary: true)
        .AddPublication("roads-view-layer", "roads-view", "roads-data", layerIndex: 0, storageBindingId: "roads-storage")
        .AddPublication("connected-layer", "parcels", "parcels-data", layerIndex: 0, storageBindingId: "parcels-storage")
        .Build();
}
