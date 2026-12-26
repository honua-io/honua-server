// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    [UnitTest]
    public async Task ProcessJob_ExecutorNamesAnErrorCode_StoresItWithTheFailure()
    {
        var job = CreateProvisioningJob() with { RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.Zero } };
        var writes = new List<ExecutionJobRecord>();
        var jobStore = Substitute.For<IExecutionJobStore>().WithTrySet();
        jobStore.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        jobStore.When(store => store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()))
            .Do(call => writes.Add(call.Arg<ExecutionJobRecord>()));
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        executor.ExecuteAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(JobExecutionResult.InvalidInput("The object could not be read.") with { ErrorCode = "object_forbidden" });
        var service = new JobExecutionService(
            Substitute.For<IJobQueue>(), jobStore, [executor], new ExecutionJobCancellationTokens(), [],
            Substitute.For<IExecutionLogStore>(), NullLogger<JobExecutionService>.Instance);

        await InvokeProcessJobAsync(service, job.OperationId, job.ClaimedBy!);

        writes[^1].Status.Should().Be(ExecutionJobStatus.Failed);
        writes[^1].ErrorMessage.Should().Be("The object could not be read.");
        writes[^1].ErrorCode.Should().Be("object_forbidden");
    }
}
