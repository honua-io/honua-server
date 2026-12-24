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
    [Theory]
    [InlineData(42, 0, 42, 0)]
    [InlineData(42, null, 7, 42)]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_SubmitterMayNotLoadTheDatasetOfTheTable_IsDenied(
        int storageNumber, int? layerIndex, int writableStorageNumber, int writableLayerIndex)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.FeatureServer])
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: storageNumber)
            .AddStorageBinding("bind-b", "res-b", "etl.roads", storageLayerId: writableStorageNumber)
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: writableLayerIndex, storageBindingId: "bind-b");
        if (layerIndex is { } index)
        {
            graph = graph.AddPublication("pub-a", "svc-a", "res-a", layerIndex: index, storageBindingId: "bind-a");
        }

        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, ScopeFactory(graph.Build(), ["svc-b"]));

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", "append"));

        status.Should().Be(ExecutionJobStatus.Failed, message);
        sink.Request.Should().BeNull();
    }

    private static IServiceScopeFactory ScopeFactory(MetadataV2Graph graph, HashSet<string> grantedServices)
    {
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
