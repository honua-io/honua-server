// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using NSubstitute;
using InfrastructureStatus = Honua.Core.Features.Infrastructure.Domain.OperationStatus;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationRequestContractTests
{
    private const string AcceptedExportBody = """{"success":true,"data":{"id":"roads","status":"running","jobId":"export-job-1"}}""";

    [UnitTest]
    public async Task SubmitAsync_StartedExport_ReportsQueuedHandleWithJobId()
    {
        var handle = await SubmitExportAsync(AcceptedExportBody, HttpStatusCode.Accepted);

        handle.Status.Should().Be(OperationHandleStatus.Queued);
        handle.JobId.Should().Be("export-job-1");
        handle.Result!.Summary.Should().EndWith("queued.");
    }

    [UnitTheory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("""{"success":true,"data":{"id":"roads","jobId":null}}""")]
    public async Task SubmitAsync_AcceptedExportWithoutJob_ReportsIndeterminate(string payload)
    {
        var handle = await SubmitExportAsync(payload, HttpStatusCode.Accepted);

        handle.Status.Should().Be(OperationHandleStatus.Indeterminate);
        handle.JobId.Should().BeNull();
        handle.Reason.Should().Contain("did not return a job id");
    }

    [UnitTheory]
    [InlineData(InfrastructureStatus.Queued, OperationHandleStatus.Queued)]
    [InlineData(InfrastructureStatus.Processing, OperationHandleStatus.Running)]
    [InlineData(InfrastructureStatus.Completed, OperationHandleStatus.Completed)]
    [InlineData(InfrastructureStatus.Failed, OperationHandleStatus.Failed)]
    [InlineData(InfrastructureStatus.Cancelled, OperationHandleStatus.Cancelled)]
    public async Task GetStatusAsync_StartedExport_FollowsItsJob(InfrastructureStatus job, OperationHandleStatus expected)
    {
        var jobs = Substitute.For<ITileCacheJobService>();
        jobs.GetAsync("export-job-1", Arg.Any<CancellationToken>()).Returns(new TileOperationProgress
        {
            JobId = "export-job-1",
            Operation = "export",
            Status = job,
            ErrorMessage = job == InfrastructureStatus.Failed ? "The export ran out of disk." : null,
        });

        var status = await ReadExportStatusAsync(jobs);

        status.Status.Should().Be(expected);
        status.Result!.Summary.Should().EndWith($"{expected}.");
        status.Reason.Should().Be(job == InfrastructureStatus.Failed ? "The export ran out of disk." : null);
    }

    [UnitTest]
    public async Task GetStatusAsync_ExportJobGone_ReportsIndeterminate()
    {
        var jobs = Substitute.For<ITileCacheJobService>();
        jobs.GetAsync("export-job-1", Arg.Any<CancellationToken>()).Returns((TileOperationProgress?)null);

        (await ReadExportStatusAsync(jobs)).Status.Should().Be(OperationHandleStatus.Indeterminate);
    }

    private static async Task<OperationHandle> SubmitExportAsync(string payload, HttpStatusCode statusCode)
    {
        using var handler = new CaptureHandler(payload, statusCode);
        using var client = new HttpClient(handler);
        var executor = CreateOperate("admin.exports.create", client);
        return await executor.SubmitAsync(new OperationRequest { OperationId = executor.OperationId }, new OperationPolicyContext());
    }

    private static async Task<OperationStatus> ReadExportStatusAsync(ITileCacheJobService jobs)
    {
        var handle = await SubmitExportAsync(AcceptedExportBody, HttpStatusCode.Accepted);
        var executor = new AdminOperateOperationExecutor(
            AdminOperateOperationCatalog.Definitions.Single(d => d.OperationId == "admin.exports.create"),
            AdminOperateOperationCatalog.Descriptors.Single(d => d.OperationId == "admin.exports.create"),
            Substitute.For<IHttpClientFactory>(), Context(), new InMemoryAdminApiKeyStore(TimeProvider.System), TimeProvider.System,
            new OperationLineageAttestationStore(TimeProvider.System))
        {
            ExportJobs = jobs,
        };
        return await executor.GetStatusAsync(handle);
    }
}
