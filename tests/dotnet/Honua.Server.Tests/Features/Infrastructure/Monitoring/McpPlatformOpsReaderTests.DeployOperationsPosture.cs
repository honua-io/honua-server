// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class McpPlatformOpsReaderTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetDeployOperations_List_OperationsOlderThanFiveMinutes_ReportsCompletePostureWithReturnedWindow()
    {
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-old-list",
                targetId: "serving-us-west",
                desiredRevision: "rev-2",
                currentRevision: "rev-1",
                status: WorkflowOperationStatus.Succeeded,
                createdAt: updatedAt));
        using var services = CreateServices();
        var reader = CreateReader(store: store, services: services);

        var result = await reader.GetDeployOperationsAsync(
            CreatePrincipal(),
            new McpDeployOperationsArgument(),
            CancellationToken.None);

        AssertHealthyDeployOperationsPosture(result.GetProperty("evidencePosture"), beforeCall, updatedAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetDeployOperations_ById_OperationOlderThanFiveMinutes_ReportsCompletePostureWithReturnedWindow()
    {
        var updatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-old-single",
                targetId: "serving-us-west",
                desiredRevision: "rev-7",
                currentRevision: "rev-6",
                status: WorkflowOperationStatus.Succeeded,
                createdAt: updatedAt));
        using var services = CreateServices();
        var reader = CreateReader(store: store, services: services);

        var result = await reader.GetDeployOperationsAsync(
            CreatePrincipal(),
            new McpDeployOperationsArgument { OperationId = "op-old-single" },
            CancellationToken.None);

        AssertHealthyDeployOperationsPosture(result.GetProperty("evidencePosture"), beforeCall, updatedAt);
    }

    private static void AssertHealthyDeployOperationsPosture(
        JsonElement posture,
        DateTimeOffset beforeCall,
        DateTimeOffset expectedUpdatedAt)
    {
        posture.GetProperty("status").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        var source = posture.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        source.GetProperty("sourceId").GetString().Should().Be(EvidencePostureVocabulary.SourceIds.DeployOperations);
        source.GetProperty("completeness").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        source.GetProperty("reasonCodes").EnumerateArray().Should().BeEmpty();
        source.GetProperty("observedAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("lastSuccessfulAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("coverage").GetProperty("returnedFrom").GetDateTimeOffset().Should().Be(expectedUpdatedAt);
        source.GetProperty("coverage").GetProperty("returnedTo").GetDateTimeOffset().Should().Be(expectedUpdatedAt);
    }
}
