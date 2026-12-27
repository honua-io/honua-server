// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AgentToolCallOutcomeTests
{
    [UnitTest]
    public void From_IngestWithDroppedRows_KeepsCountsWarningsAndFirstRowErrors()
    {
        var outcome = AgentToolCallOutcome.From(Result("""
            {
              "success": true,
              "rowCount": 2,
              "failedRowCount": 1,
              "warningCount": 1,
              "connectionId": null,
              "warnings": ["1 feature(s) were skipped."],
              "rowErrors": [{ "row": 3, "code": "INVALID_COORDINATE", "message": "Latitude 95 is out of range." }]
            }
            """));

        outcome.Values.Should().Contain("rowCount", "2")
            .And.Contain("failedRowCount", "1")
            .And.Contain("warningCount", "1")
            .And.Contain("rowErrorCount", "1")
            .And.Contain("warnings", "1 feature(s) were skipped.");
        outcome.Values["rowErrors"].Should().Contain("Latitude 95 is out of range.");
        outcome.CompletionSummary("honua_ingest_dataset")
            .Should().Be("Ran honua_ingest_dataset with 1 warning(s) and 1 row error(s).");
    }

    [UnitTest]
    public void From_ManyRowErrors_ReportsTheCountAndABoundedSample()
    {
        var rowErrors = string.Join(',', Enumerable.Range(1, 50).Select(row =>
            $$"""{ "row": {{row}}, "code": "INVALID_COORDINATE", "message": "{{new string('x', 600)}}" }"""));

        var outcome = AgentToolCallOutcome.From(Result($$"""{ "success": true, "rowErrors": [{{rowErrors}}] }"""));

        outcome.Values["rowErrorCount"].Should().Be("50");
        outcome.Values["rowErrors"].Length.Should().BeLessThanOrEqualTo(2000);
        outcome.Values["rowErrors"].Should().Contain("\"row\": 1,").And.NotContain("\"row\": 6,");
        using var sample = JsonDocument.Parse(outcome.Values["rowErrors"]);
        sample.RootElement.GetArrayLength().Should().BeInRange(1, 5);
    }

    [UnitTest]
    public void CompletionSummary_CleanRun_StaysPlain()
        => AgentToolCallOutcome.From(Result("""{ "success": true, "warnings": [], "rowErrors": [] }"""))
            .CompletionSummary("honua_ingest_dataset").Should().Be("Ran honua_ingest_dataset.");

    [UnitTest]
    public void ResolveNonErrorStatus_QueuedPublishWithJobId_TracksJob()
    {
        var outcome = AgentToolCallOutcome.From(Result("""
            {
              "status": "Queued",
              "operationId": "service.publish",
              "jobId": "job-publish-42"
            }
            """)).ResolveNonErrorStatus(PublishResultTool.ToolName);

        outcome.Status.Should().Be(OperationHandleStatus.Queued);
        outcome.TracksJob.Should().BeTrue();
        outcome.JobId.Should().Be("job-publish-42");
        outcome.Summary(PublishResultTool.ToolName).Should().Be("Queued honua_publish_result (job job-publish-42).");
    }

    [UnitTest]
    public void ResolveNonErrorStatus_QueuedPublishWithoutJobId_IsIndeterminate()
    {
        var outcome = AgentToolCallOutcome.From(Result("""
            {
              "status": "Queued",
              "operationId": "service.publish"
            }
            """)).ResolveNonErrorStatus(PublishResultTool.ToolName);

        outcome.Status.Should().Be(OperationHandleStatus.Indeterminate);
        outcome.TracksJob.Should().BeFalse();
        outcome.Message.Should().Contain("without a job id");
    }

    [UnitTest]
    public void ResolveNonErrorStatus_IndeterminatePublish_IsNotCompleted()
    {
        var outcome = AgentToolCallOutcome.From(Result("""
            {
              "status": "Indeterminate",
              "operationId": "service.publish",
              "message": "Publish timed out after dispatch."
            }
            """)).ResolveNonErrorStatus(PublishResultTool.ToolName);

        outcome.Status.Should().Be(OperationHandleStatus.Indeterminate);
        outcome.Message.Should().Be("Publish timed out after dispatch.");
        outcome.Summary(PublishResultTool.ToolName).Should().Contain("unknown outcome");
    }

    [UnitTheory]
    [InlineData(OperationHandleStatus.Completed, null)]
    [InlineData(OperationHandleStatus.Failed, "Background publish failed.")]
    public async Task GetStatusAsync_QueuedPublishResult_FollowsServicePublishJob(
        OperationHandleStatus expectedStatus,
        string? expectedReason)
    {
        var publishExecutor = Substitute.For<IOperationExecutor>();
        publishExecutor.OperationId.Returns(PublishResultTool.PublishOperationId);
        var handle = QueuedPublishHandle("job-publish-99");
        publishExecutor.GetStatusAsync(handle, Arg.Any<CancellationToken>())
            .Returns(ExpectedPublishStatus(handle, expectedStatus, expectedReason));

        await using var services = new ServiceCollection()
            .AddSingleton(publishExecutor)
            .BuildServiceProvider();
        var observed = await new AgentToolCallExecutor(services).GetStatusAsync(handle, CancellationToken.None);

        observed.Status.Should().Be(expectedStatus);
        observed.Reason.Should().Be(expectedReason);
        if (expectedStatus == OperationHandleStatus.Completed)
        {
            observed.ResourceIds.Should().Contain("serviceName", "parcels")
                .And.Contain("serviceLayerIndex", "0");
        }
    }

    private static OperationHandle QueuedPublishHandle(string jobId) => new()
    {
        OperationInstanceId = "opinst-1",
        OperationId = McpApprovedToolCall.OperationId,
        CorrelationId = "corr-1",
        Status = OperationHandleStatus.Queued,
        JobId = jobId,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ResourceIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operationId"] = PublishResultTool.PublishOperationId,
            ["jobId"] = jobId,
        },
    };

    private static OperationStatus ExpectedPublishStatus(
        OperationHandle handle,
        OperationHandleStatus status,
        string? reason) => new()
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = handle.OperationId,
            CorrelationId = handle.CorrelationId,
            Status = status,
            JobId = handle.JobId,
            Reason = reason,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            ResourceIds = status == OperationHandleStatus.Completed
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["serviceName"] = "parcels",
                    ["serviceLayerIndex"] = "0",
                }
                : new Dictionary<string, string>(StringComparer.Ordinal),
        };

    private static McpToolsCallResult Result(string structured)
    {
        using var document = JsonDocument.Parse(structured);
        return new McpToolsCallResult { StructuredContent = document.RootElement.Clone() };
    }
}
