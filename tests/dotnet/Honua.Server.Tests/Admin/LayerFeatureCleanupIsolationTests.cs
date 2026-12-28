// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Admin;

[Trait("Tier", "Fast")]
public sealed class LayerFeatureCleanupIsolationTests
{
    [Fact]
    public async Task LayerFeatureCleanupWork_ExecuteAsync_IgnoresForeignPayloadConnectionAndUsesServerConnection()
    {
        const string serverConnectionString = "Host=server.internal;Port=5432;Database=honua_server;Username=honua;Password=secret";
        var foreignConnectionId = Guid.NewGuid();
        var resolver = CreateThrowingConnectionResolver();
        var (publishing, capturedConnections) = CreateRecordingPublishingService();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = serverConnectionString })
            .Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(resolver)
            .AddSingleton(publishing)
            .BuildServiceProvider();
        var payload = new LayerFeatureCleanupJobPayload
        {
            ConnectionId = foreignConnectionId,
            ConnectionKey = foreignConnectionId.ToString("D"),
            LayerIds = [42],
            BatchSize = 100
        };
        var runtime = new LayerFeatureCleanupRuntime(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

        var result = await LayerFeatureCleanupWork.ExecuteAsync(runtime, new(payload, null), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        await resolver.DidNotReceiveWithAnyArgs().ResolveConnectionStringAsync(default(Guid), default);
        await resolver.DidNotReceiveWithAnyArgs().ResolveConnectionStringAsync(default(string)!, default);
        capturedConnections.Should().Equal(serverConnectionString);
    }

    [Fact]
    public async Task LayerFeatureCleanupWork_ExecuteAsync_FallsBackToAdoNetProviderWhenConfigurationMissing()
    {
        const string providerConnectionString = "Host=provider.internal;Port=5432;Database=honua_provider;Username=honua";
        var (publishing, capturedConnections) = CreateRecordingPublishingService();
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.GetConnectionString().Returns(providerConnectionString);
        var services = new ServiceCollection()
            .AddSingleton(provider)
            .AddSingleton(CreateThrowingConnectionResolver())
            .AddSingleton(publishing)
            .BuildServiceProvider();
        var payload = new LayerFeatureCleanupJobPayload
        {
            ConnectionId = Guid.NewGuid(),
            ConnectionKey = "foreign-key",
            LayerIds = [7],
            BatchSize = 50
        };
        var runtime = new LayerFeatureCleanupRuntime(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

        var result = await LayerFeatureCleanupWork.ExecuteAsync(runtime, new(payload, null), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        capturedConnections.Should().Equal(providerConnectionString);
    }

    [Fact]
    public async Task LayerFeatureCleanupDispatcher_EnqueueAsync_StoresBuiltInConnectionIdInPayload()
    {
        var foreignRouteId = Guid.NewGuid();
        var created = new List<ExecutionJobRecord>();
        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                created.Add(call.ArgAt<ExecutionJobRecord>(0));
                return Task.FromResult(true);
            });
        var queue = Substitute.For<IJobQueue>();
        var services = new ServiceCollection().AddSingleton(jobStore).AddSingleton(queue).BuildServiceProvider();
        var request = new LayerFeatureCleanupEnqueueRequest
        {
            ConnectionId = foreignRouteId,
            ConnectionKey = foreignRouteId.ToString("D"),
            Target = LayerDeletionTarget.Layer(99),
            Result = new LayerDeletionResult
            {
                DeletedStorageLayerIds = [99],
                UnlinkedStorageLayerIds = [],
                ServiceNames = ["svc"],
                DeletedFeatureRows = 0,
                PendingFeatureCleanupLayerIds = [99],
                DeletedReplicaIds = [],
                DeletedExportIds = []
            }
        };

        await LayerFeatureCleanupDispatcher.EnqueueAsync(request, new DefaultHttpContext { RequestServices = services }, NullLogger.Instance);

        var job = created.Should().ContainSingle().Which;
        var payload = LayerFeatureCleanupJobPayload.ParseOrNull(job.Spec.Parameters);
        payload.Should().NotBeNull();
        payload!.ConnectionId.Should().Be(ManagedDataConnection.Id);
        payload.ConnectionKey.Should().Be(ManagedDataConnection.Id.ToString("D"));
        job.Spec.Parameters[ExecutionJobParameterKeys.ResourceRefs].Should().Contain(foreignRouteId.ToString("D"));
    }

    private static ISecureConnectionResolver CreateThrowingConnectionResolver()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("Cleanup must not resolve a route connection."));
        resolver.ResolveConnectionStringAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("Cleanup must not resolve a route connection."));
        return resolver;
    }

    private static (ILayerPublishingService Service, List<string> CapturedConnections) CreateRecordingPublishingService()
    {
        var captured = new List<string>();
        var service = Substitute.For<ILayerPublishingService>();
        service.DeleteOrphanedFeatureRowsBatchAsync(
                Arg.Any<string>(),
                Arg.Any<FeatureCleanupBatchRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured.Add(call.ArgAt<string>(0));
                return Task.FromResult(0);
            });
        return (service, captured);
    }
}
