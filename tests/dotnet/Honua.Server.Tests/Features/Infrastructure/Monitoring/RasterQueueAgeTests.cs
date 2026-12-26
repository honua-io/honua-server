// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class RasterQueueAgeTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void EmptyQueue_ReportsZeroForBothPlacements()
        => RasterQueueAge.OldestWaitSeconds([], Now).Should().Equal(Ages(local: 0, batch: 0));

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void OldestWaitingJob_SetsTheAgeOfItsPlacement()
    {
        ExecutionJobRecord[] jobs =
        [
            Waiting(BatchComputeTargetKind.LocalProcess, minutes: 3),
            Waiting(BatchComputeTargetKind.LocalProcess, minutes: 1),
            Waiting(BatchComputeTargetKind.AwsBatch, minutes: 20) with { ProviderOperationId = "provider-job", AttemptCount = 1 },
        ];

        RasterQueueAge.OldestWaitSeconds(jobs, Now).Should().Equal(Ages(local: 180, batch: 1200));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void JobsThatAreNotWaitingForARasterWorker_AreIgnored()
    {
        var job = Waiting(BatchComputeTargetKind.LocalProcess, minutes: 60);
        ExecutionJobRecord[] jobs =
        [
            job with { Status = ExecutionJobStatus.Running },
            job with { Spec = job.Spec with { RuntimeProfile = RuntimeProfiles.Managed } },
            job with { Spec = job.Spec with { Kind = ExecutionJobKind.TileExport } },
            job with { AttemptCount = 1, NextRetryAt = Now.AddMinutes(5) },
        ];

        RasterQueueAge.OldestWaitSeconds(jobs, Now).Should().Equal(Ages(local: 0, batch: 0));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RetriedJob_WaitsSinceItsRetryBecameDue()
    {
        var job = Waiting(BatchComputeTargetKind.LocalProcess, minutes: 60) with
        {
            AttemptCount = 1,
            NextRetryAt = Now.AddMinutes(-2),
        };

        RasterQueueAge.OldestWaitSeconds([job], Now).Should().Equal(Ages(local: 120, batch: 0));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ResubmittedBatchJob_WaitsSinceItsLastTransition()
    {
        var job = Waiting(BatchComputeTargetKind.AwsBatch, minutes: 60) with
        {
            AttemptCount = 2,
            UpdatedAt = Now.AddMinutes(-4),
        };

        RasterQueueAge.OldestWaitSeconds([job], Now).Should().Equal(Ages(local: 0, batch: 240));
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(1)]
    [Operation(Operations.TestInfrastructure)]
    public void RequeuedLocalJob_DoesNotCountItsEarlierRunAsWaiting(int manualRetries)
    {
        var job = Waiting(BatchComputeTargetKind.LocalProcess, minutes: 60) with
        {
            AttemptCount = 1,
            ManualRetryGeneration = manualRetries,
            UpdatedAt = Now.AddMinutes(-1),
        };

        RasterQueueAge.OldestWaitSeconds([job], Now).Should().Equal(Ages(local: 60, batch: 0));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ManuallyRetriedJobThatNeverStarted_WaitsSinceTheRetry()
    {
        var job = Waiting(BatchComputeTargetKind.LocalProcess, minutes: 60) with
        {
            ManualRetryGeneration = 1,
            UpdatedAt = Now.AddMinutes(-1),
        };

        RasterQueueAge.OldestWaitSeconds([job], Now).Should().Equal(Ages(local: 60, batch: 0));
    }

    private static Dictionary<RasterExecutionPlacement, double> Ages(double local, double batch) => new()
    {
        [RasterExecutionPlacement.Local] = local,
        [RasterExecutionPlacement.Batch] = batch,
    };

    private static ExecutionJobRecord Waiting(BatchComputeTargetKind target, int minutes) => new()
    {
        OperationId = Guid.NewGuid().ToString("N"),
        Status = ExecutionJobStatus.Queued,
        CreatedAt = Now.AddMinutes(-minutes),
        UpdatedAt = Now.AddMinutes(-minutes),
        Spec = new ExecutionJobSpec
        {
            TargetKind = target,
            Backend = "test-backend",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "test-workload",
            RuntimeProfile = RuntimeProfiles.Native,
        },
    };
}
