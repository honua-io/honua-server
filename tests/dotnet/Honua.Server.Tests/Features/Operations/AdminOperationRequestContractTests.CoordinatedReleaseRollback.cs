// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Operations.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationRequestContractTests
{
    [UnitTheory]
    [InlineData("""{"status":"RolledBack"}""", OperationHandleStatus.Completed)]
    [InlineData("""{"status":"RollbackRequested"}""", OperationHandleStatus.Running)]
    [InlineData("""{"status":"Reconciling"}""", OperationHandleStatus.Running)]
    [InlineData("""{"status":"Submitted"}""", OperationHandleStatus.Running)]
    [InlineData("""{"status":"Failed","errorMessage":"container revert failed"}""", OperationHandleStatus.Failed)]
    [InlineData("""{"status":"ManualInterventionRequired","errorMessage":"manual step needed"}""", OperationHandleStatus.Indeterminate)]
    [InlineData("""{"status":"Succeeded"}""", OperationHandleStatus.Indeterminate)]
    [InlineData("""{"status":"Planned"}""", OperationHandleStatus.Indeterminate)]
    [InlineData("""{"ok":true}""", OperationHandleStatus.Indeterminate)]
    [InlineData("not-json", OperationHandleStatus.Indeterminate)]
    public async Task SubmitAsync_CoordinatedReleaseRollback_FollowsReleaseStatus(string payload, OperationHandleStatus expected)
    {
        var handle = await SubmitCoordinatedReleaseRollbackAsync(payload, HttpStatusCode.OK);

        handle.Status.Should().Be(expected);
        if (payload.Contains("container revert failed", StringComparison.Ordinal))
        {
            handle.Reason.Should().Be("container revert failed");
        }
        else if (payload.Contains("manual step needed", StringComparison.Ordinal))
        {
            handle.Reason.Should().Be("manual step needed");
        }
    }

    [UnitTest]
    public async Task SubmitAsync_CoordinatedReleaseRollback_ServiceUnavailableReportsIndeterminate()
    {
        var handle = await SubmitCoordinatedReleaseRollbackAsync(
            """{"detail":"rollback outcome unknown"}""",
            HttpStatusCode.ServiceUnavailable);

        handle.Status.Should().Be(OperationHandleStatus.Indeterminate);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task SubmitAsync_CoordinatedReleaseRollback_DefiniteErrorHttpStatusReportsFailed(HttpStatusCode statusCode)
    {
        var handle = await SubmitCoordinatedReleaseRollbackAsync("""{"detail":"rollback refused"}""", statusCode);

        handle.Status.Should().Be(OperationHandleStatus.Failed);
    }

    private static async Task<OperationHandle> SubmitCoordinatedReleaseRollbackAsync(string payload, HttpStatusCode statusCode)
    {
        using var handler = new CaptureHandler(payload, statusCode);
        using var client = new HttpClient(handler);
        var executor = CreateOperate("admin.metadata.coordinated-releases.rollback", client);
        return await executor.SubmitAsync(
            new OperationRequest
            {
                OperationId = executor.OperationId,
                Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["operationId"] = "release-1",
                },
            },
            new OperationPolicyContext());
    }
}
