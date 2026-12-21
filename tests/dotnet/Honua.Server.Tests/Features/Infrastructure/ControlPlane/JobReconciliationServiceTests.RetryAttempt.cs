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

public sealed partial class JobReconciliationServiceTests
{
    [UnitTest]
    public async Task HeartbeatExpiry_RetryWhenPreRetryAttemptCountAdvanced_UsesPreRetryAttemptCountInPhase()
    {
        var initial = CreateExpiredJob(attemptCount: 1, maxAttempts: 5);
        var refreshed = initial with { AttemptCount = 2 };
        var jobStore = Substitute.For<IExecutionJobStore>().WithTrySet();
        jobStore.ListActiveAsync(kind: null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns([initial]);
        jobStore.GetAsync(initial.OperationId, Arg.Any<CancellationToken>())
            .Returns(initial, refreshed);

        using var service = new JobReconciliationService(
            jobStore,
            Substitute.For<IJobQueue>(),
            Substitute.For<IQueueClaimReconciler>(),
            new ExecutionJobCancellationTokens(),
            Array.Empty<IJobTerminalCallback>(),
            Substitute.For<IExecutionLogStore>(),
            NullLogger<JobReconciliationService>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await RunSingleSweepAsync(service, cts.Token);

        var written = ArgumentsOf(jobStore, nameof(IExecutionJobStore.TrySetAsync))
            .OfType<ExecutionJobRecord>()
            .LastOrDefault();
        written.Should().NotBeNull();
        written!.CurrentPhase.Should().Be("Retrying (attempt 3/5)");
    }
}
