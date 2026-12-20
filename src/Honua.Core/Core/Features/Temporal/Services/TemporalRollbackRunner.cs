// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Temporal.Services;

public sealed class TemporalRollbackRunner(ITemporalCorrectiveJobSink jobSink, IServiceScopeFactory scopeFactory)
    : ITemporalRollbackRunner
{
    public async Task<TemporalRollbackJobHandle> SubmitRollbackAsync(
        TemporalRollbackSubmission submission,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);

        var (jobId, status) = await jobSink
            .SubmitAsync(
                new TemporalCorrectiveJob
                {
                    OperationName = "temporal.rollback",
                    ServiceId = submission.ServiceId,
                    LayerId = submission.LayerId,
                    Work = token => RunInOwnScopeAsync(submission, token)
                },
                cancellationToken)
            .ConfigureAwait(false);

        return new TemporalRollbackJobHandle(
            JobId: jobId,
            ServiceId: submission.ServiceId,
            LayerId: submission.LayerId,
            TargetCheckpoint: submission.Target,
            Status: status);
    }

    // The job outlives the submitting request, so it must not use that request's scoped services.
    private async Task RunInOwnScopeAsync(TemporalRollbackSubmission submission, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TemporalRollbackExecution>()
            .RunAsync(submission, cancellationToken)
            .ConfigureAwait(false);
    }
}
