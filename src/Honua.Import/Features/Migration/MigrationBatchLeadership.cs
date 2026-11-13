// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Microsoft.Extensions.Hosting;

namespace Honua.Migration;

internal sealed class MigrationBatchLeadership(IDistributedLeaderElection election)
{
    public IDistributedLeaderElection Election { get; } = election;

    public static MigrationBatchLeadership Create(ILeaseStore? leases, IHostEnvironment environment)
    {
        // Batch hosts retain the import leadership key during rolling upgrades.
        IDistributedLeaderElection election = leases is not null
            ? new LeaseLeaderElection(leases, "geoservices:import:leader", LeaseLeaderElection.DefaultLeaseDuration)
            : environment.IsDevelopment() || environment.IsEnvironment("Test")
                ? new NodeLocalLeaderElection()
                : new UnelectedLeaderElection();
        return new MigrationBatchLeadership(election);
    }

    public async Task RunWhileLeaderAsync(Func<CancellationToken, Task> advance, CancellationToken cancellationToken)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = RenewAsync(work, renewal.Token, cancellationToken);
        try
        {
            await advance(work.Token).ConfigureAwait(false);
        }
        finally
        {
            await renewal.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (renewal.IsCancellationRequested)
            {
            }
        }
    }

    private async Task RenewAsync(
        CancellationTokenSource work,
        CancellationToken renewalToken,
        CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), renewalToken).ConfigureAwait(false);
                // Finishing a batch stops future ticks without interrupting shared lease renewal.
                if (!await Election.HeartbeatAsync(stoppingToken).ConfigureAwait(false))
                {
                    await work.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException &&
            !(ex is OperationCanceledException && renewalToken.IsCancellationRequested))
        {
            await work.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }
}
