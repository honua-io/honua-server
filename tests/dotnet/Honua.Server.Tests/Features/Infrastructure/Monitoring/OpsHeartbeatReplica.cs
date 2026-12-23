// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Monitoring;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

internal sealed class OpsHeartbeatReplica : IReadinessCheckService, IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly OpsHeartbeatCoordinator _coordinator;

    public OpsHeartbeatReplica(IExecutionJobStore jobStore, IOpsHeartbeatPublisher publisher, TimeProvider? clock = null)
    {
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(clock ?? TimeProvider.System)
            .AddSingleton<IReadinessCheckService>(this)
            .AddSingleton(Migrations)
            .AddSingleton<OpsHeartbeatHealthMetricsSampler>()
            .BuildServiceProvider();
        _coordinator = new OpsHeartbeatCoordinator(
            jobStore, publisher, _services.GetRequiredService<IServiceScopeFactory>(), clock)
        {
            ReadinessTimeout = TimeSpan.FromMilliseconds(100),
            NotReadyLeaseTimeout = TimeSpan.FromSeconds(3),
        };
    }

    public MigrationState Migrations { get; } = new();

    public bool IsReady { get; set; } = true;

    public bool ReadinessHangs { get; init; }

    public Task PublishAsync(string stackName) => _coordinator.PublishAsync(stackName, CancellationToken.None);

    public async Task<ReadinessResult> CheckReadinessAsync(CancellationToken cancellationToken = default)
    {
        if (ReadinessHangs)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return IsReady
            ? ReadinessResult.Ready()
            : ReadinessResult.NotReady("Database unavailable", ReadinessReasonCodes.DatabaseUnavailable);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();
}
