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
    public void FindExistingLayerIds_MultipleLayersBoundToSameTable_ReturnsAllDistinctLayerIds()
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

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "parcels")
            .Should().BeEquivalentTo([42, 43]);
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
        var permissions = Substitute.For<IPermissionResolver>();
        permissions.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<AuthorizationOperation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var service = call.ArgAt<string>(2);
                return grantedServices.Contains(service)
                    ? PermissionDecision.Allow(new PermissionGrant { Service = service, Layer = "*", Operation = "write" })
                    : PermissionDecision.NoMatch();
            });
        var services = new ServiceCollection();
        services.AddOptions<RbacOptions>();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(permissions);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}
