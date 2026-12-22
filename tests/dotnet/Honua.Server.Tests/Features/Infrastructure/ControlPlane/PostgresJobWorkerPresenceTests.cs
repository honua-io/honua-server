// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.PostgresJobQueueTestJobs;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresJobWorkerPresenceTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private static readonly TimeSpan PastTheWindow = JobWorkerPresenceTiming.Window + TimeSpan.FromMinutes(1);
    private static readonly QueuedJobSpec NativeJob = new() { RuntimeProfile = RuntimeProfiles.Native };

    [IntegrationTest]
    public async Task HasRecentWorkerAsync_WorkerRestartsWithinTheWindow_StaysTrueUntilTheWindowPasses()
    {
        await using var harness = await CreateHarnessAsync();
        var presence = new PostgresJobWorkerPresence(harness.Database);
        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Native, default)).Should().BeFalse();

        await presence.AnnounceAsync([RuntimeProfiles.Native], default);
        await AgePresenceAsync(harness, JobWorkerPresenceTiming.Window - TimeSpan.FromMinutes(1));
        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Native, default)).Should().BeTrue();

        await AgePresenceAsync(harness, PastTheWindow);
        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Native, default)).Should().BeFalse();

        await presence.AnnounceAsync([RuntimeProfiles.Managed, RuntimeProfiles.Native], default);
        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Native, default)).Should().BeTrue();
    }

    [IntegrationTest]
    public async Task TryAnnounceAsync_AnnouncesEveryProfileItsExecutorsAccept()
    {
        await using var harness = await CreateHarnessAsync();
        var presence = new PostgresJobWorkerPresence(harness.Database);
        var executor = Substitute.For<IJobExecutor>();
        executor.AcceptedRuntimeProfiles.Returns(new HashSet<string> { RuntimeProfiles.Native });
        using var announcer = new JobWorkerPresenceAnnouncer([executor], NullLogger<JobWorkerPresenceAnnouncer>.Instance, presence);

        (await announcer.TryAnnounceAsync(presence, default)).Should().BeTrue();

        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Native, default)).Should().BeTrue();
        (await presence.HasRecentWorkerAsync(RuntimeProfiles.Managed, default)).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task SweepAsync_QueuedJobNoWorkerCanClaim_FailsItAndNotifies()
    {
        await using var harness = await CreateHarnessAsync();
        var stranded = await CreateAgedJobAsync(harness, "stranded", NativeJob);
        var recent = await CreateEnqueuedJobAsync(harness, "recent", spec: NativeJob);
        var managed = await CreateAgedJobAsync(harness, "managed", new QueuedJobSpec());
        var callback = Substitute.For<IJobTerminalCallback>();

        await SweepAsync(harness, new RuntimeProfileAvailability(), callback);

        var failed = (await harness.JobStore.GetAsync(stranded))!;
        failed.Status.Should().Be(ExecutionJobStatus.Failed);
        failed.ErrorMessage.Should().Contain("native GDAL worker");
        (await harness.IsInQueueAsync(stranded)).Should().BeFalse();
        await callback.Received(1).OnTerminalAsync(
            Arg.Is<ExecutionJobRecord>(job => job.OperationId == stranded), Arg.Any<CancellationToken>());
        (await harness.JobStore.GetAsync(recent.OperationId))!.Status.Should().Be(ExecutionJobStatus.Queued);
        (await harness.JobStore.GetAsync(managed))!.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    [IntegrationTest]
    public async Task SweepAsync_WorkerAnnouncedWithinTheWindow_LeavesTheJobQueued()
    {
        await using var harness = await CreateHarnessAsync();
        var waiting = await CreateAgedJobAsync(harness, "waiting", NativeJob);
        await new PostgresJobWorkerPresence(harness.Database).AnnounceAsync([RuntimeProfiles.Native], default);

        await SweepAsync(harness, new RuntimeProfileAvailability(), Substitute.For<IJobTerminalCallback>());

        (await harness.JobStore.GetAsync(waiting))!.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    [IntegrationTest]
    public async Task SweepAsync_LocalWorkloadDeclaresTheProfile_LeavesTheJobQueued()
    {
        await using var harness = await CreateHarnessAsync();
        var waiting = await CreateAgedJobAsync(harness, "configured", NativeJob);
        var registry = Substitute.For<IExecutionJobDefinitionRegistry>();
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new ExecutionJobDefinition
            {
                WorkloadId = "local-native",
                WorkloadName = "local-native",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = LocalBatchComputeBackend.BackendId,
                RuntimeProfile = RuntimeProfiles.Native,
            },
        ]);

        await SweepAsync(harness, new RuntimeProfileAvailability(registry), Substitute.For<IJobTerminalCallback>());

        (await harness.JobStore.GetAsync(waiting))!.Status.Should().Be(ExecutionJobStatus.Queued);
    }

    private static async Task SweepAsync(
        PostgresJobSubstrateHarness harness, RuntimeProfileAvailability availability, IJobTerminalCallback callback)
    {
        using var sweep = new UnservedJobSweepService(
            availability,
            new JobExecutionStorage(harness.Queue, harness.JobStore),
            new JobExecutionCallbacks([], [callback]),
            NullLogger<UnservedJobSweepService>.Instance,
            new PostgresJobWorkerPresence(harness.Database));
        await sweep.SweepAsync(default);
    }

    private static async Task<string> CreateAgedJobAsync(PostgresJobSubstrateHarness harness, string name, QueuedJobSpec spec)
    {
        var job = await CreateEnqueuedJobAsync(harness, name, spec: spec);
        await harness.ExecuteAsync(
            $"UPDATE {harness.JobsTable} SET updated_at = now() - @age WHERE operation_id = @operation_id",
            new NpgsqlParameter("age", PastTheWindow),
            new NpgsqlParameter("operation_id", job.OperationId));
        return job.OperationId;
    }

    private static Task AgePresenceAsync(PostgresJobSubstrateHarness harness, TimeSpan age)
        => harness.ExecuteAsync(
            $"UPDATE {harness.Database.Table("job_worker_presence")} SET last_seen_at = now() - @age", new NpgsqlParameter("age", age));

    private Task<PostgresJobSubstrateHarness> CreateHarnessAsync()
        => PostgresJobSubstrateHarness.CreateAsync(database, nameof(PostgresJobWorkerPresenceTests));
}
