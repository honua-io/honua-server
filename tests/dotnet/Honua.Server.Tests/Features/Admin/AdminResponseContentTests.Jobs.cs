// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminResponseContentTests
{
    [IntegrationTheory]
    [InlineData("artifacts")]
    [InlineData("steps")]
    [InlineData("diagnostics")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}/artifacts")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}/steps")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}/diagnostics")]
    public async Task JobArtifacts_StoredFileLink_IsPartOfTheFullAdministratorView(string view)
    {
        var job = await StoreJobAsync(ExecutionJobKind.TileCache, static job => job with
        {
            Status = ExecutionJobStatus.Succeeded,
            ArtifactReferences = [$"https://{StoredLinkHost}/published-file", "archive-file"],
        });
        await _app.GetService<IExecutionLogStore>().AppendAsync(job, new ExecutionLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = ExecutionLogLevel.Info,
            Message = "Archive published.",
        });
        using var key = await CreateKeyClientAsync("admin:read");

        (await ReadAsync(_admin, $"jobs/{job}/{view}")).Should().Contain(StoredLinkHost);
        (await ReadAsync(key, $"jobs/{job}/{view}")).Should().Contain("archive-file").And.NotContain(StoredLinkHost);
    }

    private async Task<string> StoreJobAsync(ExecutionJobKind kind, Func<ExecutionJobRecord, ExecutionJobRecord> describe)
    {
        var job = describe(new ExecutionJobRecord
        {
            OperationId = $"job-{Guid.NewGuid():N}",
            Status = ExecutionJobStatus.Queued,
            Version = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo { RequestedBy = "publisher" },
            Spec = new ExecutionJobSpec
            {
                Kind = kind,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "content",
            },
        });
        await _app.GetService<IExecutionJobStore>().SetAsync(job);
        return job.OperationId;
    }
}
