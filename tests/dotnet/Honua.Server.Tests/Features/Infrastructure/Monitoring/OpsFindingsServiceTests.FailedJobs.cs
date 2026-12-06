// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedSystemJobs_BecomeOneFindingPerWorkloadAndSkipUserImports()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport, WorkloadName = "file-import:parcels" },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Statuses.SequenceEqual(new[] { ExecutionJobStatus.Failed })),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    BuildJob("first", ExecutionJobStatus.Failed, "aws-batch") with { ErrorMessage = "Out of disk" },
                    BuildJob("second", ExecutionJobStatus.Failed, "aws-batch"),
                    BuildJob("stale", ExecutionJobStatus.Failed, "aws-batch") with { UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2) },
                    import,
                ],
            });
        var service = CreateService(jobStore: jobStore);

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.Equal("test-workload", finding.Subject.WorkloadId);
        Assert.Contains("2 runs", finding.Explanation, StringComparison.Ordinal);
        Assert.Equal(2, finding.EvidenceRefs.Count);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_FailedSystemJobBehindAPageOfImports_IsStillReported()
    {
        var jobStore = Substitute.For<IExecutionJobStore>();
        var import = BuildJob("import", ExecutionJobStatus.Failed, "local") with
        {
            Spec = BuildJob("import", ExecutionJobStatus.Failed, "local").Spec with { Kind = ExecutionJobKind.FileImport },
        };
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == null), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [import], NextCursor = "next" });
        jobStore.QueryAsync(Arg.Is<ExecutionJobQuery>(query => query.Cursor == "next"), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [BuildJob("system", ExecutionJobStatus.Failed, "aws-batch")] });

        var findings = await CreateService(jobStore: jobStore).EvaluateAsync();

        Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleBackgroundJobFailed);
    }
}
