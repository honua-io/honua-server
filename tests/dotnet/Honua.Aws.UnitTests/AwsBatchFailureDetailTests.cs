// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.Batch;
using Amazon.Batch.Model;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class AwsBatchFailureDetailTests
{
    [UnitTest]
    public void BuildJobState_FailedAttempt_CapturesReasonExitCodeAndLogStream()
    {
        var detail = new JobDetail
        {
            JobId = "batch-42",
            Status = JobStatus.FAILED,
            StatusReason = "Essential container in task exited",
            Attempts =
            [
                new AttemptDetail
                {
                    Container = new AttemptContainerDetail
                    {
                        ExitCode = 137,
                        Reason = "OutOfMemoryError: Container killed due to memory usage",
                        LogStreamName = "honua-worker/default/abc123",
                    },
                },
            ],
        };

        var state = AwsSdkBatchJobClient.BuildJobState(detail);

        Assert.Equal("Essential container in task exited", state.StatusReason);
        Assert.Equal("OutOfMemoryError: Container killed due to memory usage", state.ContainerReason);
        Assert.Equal(137, state.ExitCode);
        Assert.Equal("honua-worker/default/abc123", state.LogStreamName);
    }

    [UnitTest]
    public void BuildJobState_WhenAttemptHasNoLogStream_FallsBackToJobContainerLogStream()
    {
        var detail = new JobDetail
        {
            JobId = "batch-43",
            Status = JobStatus.FAILED,
            Container = new ContainerDetail { LogStreamName = "honua-worker/default/fallback" },
            Attempts = [new AttemptDetail { StatusReason = "Host terminated" }],
        };

        var state = AwsSdkBatchJobClient.BuildJobState(detail);

        Assert.Equal("Host terminated", state.ContainerReason);
        Assert.Equal("honua-worker/default/fallback", state.LogStreamName);
    }

    [UnitTest]
    public void BuildObservationMessage_FailedJob_IncludesReasonExitCodeAndLogStream()
    {
        var state = new AwsBatchJobState
        {
            JobId = "batch-42",
            Status = "FAILED",
            StatusReason = "Essential container in task exited",
            ContainerReason = "OutOfMemoryError",
            ExitCode = 137,
            LogStreamName = "honua-worker/default/abc123",
        };

        var message = AwsBatchComputeBackend.BuildObservationMessage(state);

        Assert.Equal(
            "AWS Batch job 'batch-42' status=FAILED: Essential container in task exited (container: OutOfMemoryError) [exitCode=137, logStream=honua-worker/default/abc123]",
            message);
    }

    [UnitTest]
    public void BuildObservationMessage_SucceededJob_OmitsExitCodeAndLogStream()
    {
        var state = new AwsBatchJobState
        {
            JobId = "batch-99",
            Status = "SUCCEEDED",
            ExitCode = 0,
            LogStreamName = "honua-worker/default/xyz789",
        };

        var message = AwsBatchComputeBackend.BuildObservationMessage(state);

        Assert.Equal("AWS Batch job 'batch-99' status=SUCCEEDED", message);
    }
}
