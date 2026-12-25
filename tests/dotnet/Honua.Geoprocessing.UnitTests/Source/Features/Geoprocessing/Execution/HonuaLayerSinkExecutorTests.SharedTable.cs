// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class HonuaLayerSinkExecutorTests
{
    [UnitTest]
    public void FindExistingLayers_MultipleDatasetsBoundToSameTable_ReturnsEachDataset()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddResource("res-c", "parcels-c")
            .AddResource("res-v", "parcels-view")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-b", "res-b", "etl.parcels", storageLayerId: 43)
            .AddStorageBinding("bind-c", "res-c", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-v", "res-v", "etl.parcels", storageLayerId: 44, storageType: MetadataV2StorageType.SqlView)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"sink-tests\"", DateTimeOffset.UnixEpoch);

        CatalogLayerWriteAccess.FindExistingLayers(snapshot, "etl", "parcels")
            .Select(static layer => (layer.DatasetId, layer.LayerId))
            .Should().BeEquivalentTo([("res-a", 42), ("res-b", 43), ("res-c", 42)]);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("upsert")]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_SharedTable_DeniedWhenCallerLacksWriteOnSecondLayer(string loadMode)
    {
        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, SharedTableScopeFactoryGrantingFirstLayer());

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", loadMode),
            ("keyFields", "key"));

        status.Should().Be(ExecutionJobStatus.Failed, message);
        sink.Request.Should().BeNull();
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("upsert")]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_SharedTable_AllowedWhenCallerHasWriteOnAllLayers(string loadMode)
    {
        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, SharedTableScopeFactoryGrantingAllLayers());

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", loadMode),
            ("keyFields", "key"));

        status.Should().Be(ExecutionJobStatus.Succeeded, message);
        sink.Request.Should().NotBeNull();
    }

    [Theory]
    [InlineData(42)]
    [InlineData(43)]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_TableSharedWithAnUnpublishedDataset_IsLoadedByAnAdministrator(int unpublishedStorageNumber)
    {
        var (status, message, request) = await LoadTableSharedWithAnUnpublishedDatasetAsync("admin", unpublishedStorageNumber);

        status.Should().Be(ExecutionJobStatus.Succeeded, message);
        request.Should().NotBeNull();
    }

    [Theory]
    [InlineData(42)]
    [InlineData(43)]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_TableSharedWithAnUnpublishedDataset_IsDeniedToAnEditorOfTheOtherDataset(int unpublishedStorageNumber)
    {
        var (status, message, request) = await LoadTableSharedWithAnUnpublishedDatasetAsync("grantee", unpublishedStorageNumber);

        status.Should().Be(ExecutionJobStatus.Failed, message);
        request.Should().BeNull();
    }

    private static async Task<(ExecutionJobStatus Status, string? Message, object? Request)> LoadTableSharedWithAnUnpublishedDatasetAsync(
        string role, int unpublishedStorageNumber)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer])
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-b", "res-b", "etl.parcels", storageLayerId: unpublishedStorageNumber)
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 0, storageBindingId: "bind-a")
            .Build();
        using var securityScope = BeginSubmitterScope(role);
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, ScopeFactory(graph, new HashSet<string>(StringComparer.Ordinal) { "svc-a" }));

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", "append"));
        return (status, message, sink.Request);
    }

    private static IServiceScopeFactory SharedTableScopeFactoryGrantingFirstLayer()
        => SharedTableScopeFactory(new HashSet<string>(StringComparer.Ordinal) { "svc-a" });

    private static IServiceScopeFactory SharedTableScopeFactoryGrantingAllLayers()
        => SharedTableScopeFactory(new HashSet<string>(StringComparer.Ordinal) { "svc-a", "svc-b" });

    private static IServiceScopeFactory SharedTableScopeFactory(HashSet<string> grantedServices)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-b", "res-b", "etl.parcels", storageLayerId: 43)
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 0, storageBindingId: "bind-a")
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 0, storageBindingId: "bind-b")
            .Build();
        return ScopeFactory(graph, grantedServices);
    }
}
