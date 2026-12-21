// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class SceneUsageEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ConcurrentReservations_NeverPassTheDeploymentLimits()
    {
        var limits = Limits(maxJobs: 3, maxStoredBytes: 100);
        var reservations = Enumerable.Range(0, 12).Select(_ => Reservation(sourceBytes: 1)).ToArray();

        var refusals = await Task.WhenAll(reservations.Select(
            reservation => Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None)));
        var admitted = reservations.Where((_, index) => refusals[index] is null).ToArray();
        admitted.Should().HaveCount(3);

        var outputs = await Task.WhenAll(admitted.Select(
            reservation => Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 40), limits, CancellationToken.None)));
        outputs.Count(refusal => refusal is null).Should().Be(2);
        outputs.Single(refusal => refusal is not null)!.Limit.Should().Be(SceneLimit.StoredBytes);

        var usage = await GetUsageAsync();
        usage.InFlight.Should().Be(new SceneInFlightUsage(Jobs: 3, SourceBytes: 3, OutputBytes: 80));
        usage.Storage.StoredBytes.Should().Be(80);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ReplayedReservationAndClose_CountOnce()
    {
        var limits = Limits(maxJobs: 1);
        var reservation = Reservation(sourceBytes: 9);
        (await Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None)).Should().BeNull();
        (await Ledger.ReserveCapacityAsync(reservation with { SourceBytes = 4 }, limits, CancellationToken.None)).Should().BeNull();
        (await GetUsageAsync()).InFlight.Should().Be(new SceneInFlightUsage(Jobs: 1, SourceBytes: 4, OutputBytes: 0));

        await Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 30), limits, CancellationToken.None);
        await Ledger.CloseAsync(new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, TimeSpan.FromSeconds(1)), CancellationToken.None);
        await Ledger.CloseAsync(
            new SceneJobClosure(reservation.JobId, SceneJobOutcome.Cancelled, RunTime: null) { OutputReclaimed = true },
            CancellationToken.None);

        var usage = await GetUsageAsync();
        usage.InFlight.Jobs.Should().Be(0);
        usage.Storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 1, Bytes: 30));
        usage.Storage.Reclaimed.Jobs.Should().Be(0);

        var reopen = () => Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None);
        await reopen.Should().ThrowAsync<InvalidOperationException>();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_ExpiredLease_FreesCapacityAndCannotReserveOutput()
    {
        var limits = Limits(maxJobs: 1);
        var crashed = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(crashed, limits with { JobLease = TimeSpan.FromMilliseconds(1) }, CancellationToken.None);
        await Task.Delay(50);

        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 1), limits, CancellationToken.None)).Should().BeNull();
        var refusal = await Ledger.ReserveOutputAsync(Output(crashed.JobId, bytes: 1), limits, CancellationToken.None);
        refusal!.Limit.Should().Be(SceneLimit.JobDuration);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_QueuedJobLeaseLapsedAndSlotTaken_RefusesTheRenewal()
    {
        var limits = Limits(maxJobs: 1);
        var queued = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(queued, limits with { JobLease = TimeSpan.FromMilliseconds(1) }, CancellationToken.None);
        await Task.Delay(50);
        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 1), limits, CancellationToken.None)).Should().BeNull();

        var renewal = await Ledger.ReserveCapacityAsync(queued, limits, CancellationToken.None);

        renewal!.Limit.Should().Be(SceneLimit.DeploymentJobs);
        renewal.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);
        (await GetUsageAsync()).InFlight.Jobs.Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_InFlightBytes_AreRetryableOnlyWhenTheSourceCanEverFit()
    {
        var limits = Limits(maxJobs: 10) with { MaxInFlightBytes = 100 };
        (await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 60), limits, CancellationToken.None)).Should().BeNull();

        var busy = await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 41), limits, CancellationToken.None);
        busy!.Limit.Should().Be(SceneLimit.DeploymentInFlightBytes);
        busy.Code.Should().Be(SceneGenerationErrorCodes.CapacityExhausted);

        var neverFits = await Ledger.ReserveCapacityAsync(Reservation(sourceBytes: 101), limits, CancellationToken.None);
        neverFits!.Limit.Should().Be(SceneLimit.DeploymentInFlightBytes);
        neverFits.Code.Should().Be(SceneGenerationErrorCodes.SourceTooLarge);
        (await GetUsageAsync()).InFlight.SourceBytes.Should().Be(60);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/scenes/usage")]
    public async Task Ledger_PartialRollback_CountsOnlyTheRemainingOutput()
    {
        var limits = Limits(maxJobs: 1);
        var reservation = Reservation(sourceBytes: 1);
        await Ledger.ReserveCapacityAsync(reservation, limits, CancellationToken.None);
        await Ledger.ReserveOutputAsync(Output(reservation.JobId, bytes: 90), limits, CancellationToken.None);

        await Ledger.CloseAsync(
            new SceneJobClosure(reservation.JobId, SceneJobOutcome.Failed, RunTime: null)
            {
                OutputRemaining = new SceneUsageTotal(Count: 1, Bytes: 12)
            },
            CancellationToken.None);

        (await GetUsageAsync()).Storage.Abandoned.Should().Be(new SceneStorageTotal(Jobs: 1, Bytes: 12));
    }

    private static SceneOutputReservation Output(Guid jobId, long bytes)
        => new(jobId, bytes, Objects: 1) { AssetRoot = $"/scenes/{jobId:N}", StoragePrefix = $"scenes/{jobId:N}" };

    private static SceneLedgerLimits Limits(int maxJobs, long? maxStoredBytes = null) => new()
    {
        MaxJobs = maxJobs,
        MaxInFlightBytes = 1000,
        MaxStoredBytes = maxStoredBytes,
        MaxJobDuration = TimeSpan.FromMinutes(1),
        JobLease = TimeSpan.FromMinutes(2),
    };
}
