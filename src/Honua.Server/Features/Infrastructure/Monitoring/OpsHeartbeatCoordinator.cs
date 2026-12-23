// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Observability.Abstractions;

namespace Honua.Server.Features.Infrastructure.Monitoring;

internal sealed class OpsHeartbeatCoordinator(
    IExecutionJobStore jobStore,
    IOpsHeartbeatPublisher publisher,
    IServiceScopeFactory? scopeFactory = null)
{
    private readonly string _owner = Guid.NewGuid().ToString("N");

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        var (isReady, sampler) = await InspectHostAsync(deadline.Token).ConfigureAwait(false);
        if (!isReady && sampler is null)
        {
            return;
        }

        var leaseKey = $"ops-heartbeat:{stackName}";
        if (!await jobStore.TryAcquireLeaseAsync(leaseKey, _owner,
            TimeSpan.FromSeconds(60), deadline.Token).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (sampler is null)
            {
                await publisher.PublishAsync(stackName, deadline.Token).ConfigureAwait(false);
                return;
            }

            var metrics = isReady
                ? await sampler.SampleReadyAsync(deadline.Token).ConfigureAwait(false)
                : await sampler.SampleNotReadyAsync(deadline.Token).ConfigureAwait(false);
            await publisher.PublishAsync(stackName, metrics, deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseLeaseBestEffortAsync(leaseKey).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(bool IsReady, OpsHeartbeatHealthMetricsSampler? Sampler)> InspectHostAsync(
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return (true, null);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var sampler = scope.ServiceProvider.GetService<OpsHeartbeatHealthMetricsSampler>();
        var readiness = scope.ServiceProvider.GetService<IReadinessCheckService>();
        if (readiness is null)
        {
            return (true, sampler);
        }

        var result = await readiness.CheckReadinessAsync(cancellationToken).ConfigureAwait(false);
        return (result.IsReady, sampler);
    }

    private async Task ReleaseLeaseBestEffortAsync(string leaseKey)
    {
        try
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await jobStore.ReleaseLeaseAsync(leaseKey, _owner, releaseTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort release so another replica can publish promptly after a transient failure.
        }
    }
}
