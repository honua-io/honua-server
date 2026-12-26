// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class PublishedOperationToolTests
{
    [UnitTheory]
    [InlineData("admin.services.access-policy.set")]
    [InlineData("admin.layer.publish")]
    public void AgentGatedAdminOperations_AreOperatorGatedAndProposalOnly(string operationId)
    {
        var descriptor = AdminApiOperationCatalog.Descriptors.Single(d => d.OperationId == operationId);
        var tool = new PublishedOperationTool(descriptor, "cat-agent", NullLogger.Instance);

        OperatorJourneyApproval.IsDirectExecute(operationId).Should().BeFalse();
        descriptor.ApprovalModel.Should().Be(OperationApprovalModel.OperatorGate);
        tool.Describe().Description.Should().Contain("proposal only");
    }

    [UnitTest]
    public void EnsurePrincipal_ReplacedMcpPrincipal_IsMarkedAsAgent()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Path = "/mcp";
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "admin")], "OperatorBearer"));

        var principal = Honua.Ai.Protocols.Mcp.McpAuthorizationHelper.EnsurePrincipal(http);

        Honua.Infrastructure.Authentication.AgentPrincipal.IsAgent(principal).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("admin.connections.create")]
    [InlineData("admin.connections.update")]
    [InlineData("admin.connections.delete")]
    [InlineData("admin.connections.tables.delete")]
    [InlineData("admin.import.upload-object")]
    public void ConnectionChanges_ByAnAgent_FileAProposal(string operationId)
    {
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(d => d.OperationId == operationId);

        OperatorJourneyApproval.IsDirectExecute(operationId).Should().BeFalse();
        AgentApprovalRule.IsGated(operationId).Should().BeTrue();
        descriptor.ApprovalModel.Should().Be(OperationApprovalModel.OperatorGate);
        new PublishedOperationTool(descriptor, "cat-agent", NullLogger.Instance).Describe().Description.Should().Contain("proposal only");
    }

    [UnitTest]
    public void ObjectStorageBrowse_IsAReadOnlyOperation()
    {
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(d => d.OperationId == "admin.connections.objects.list");

        descriptor.ApprovalModel.Should().Be(OperationApprovalModel.None);
        descriptor.Policy.SideEffectClass.Should().Be(OperationSideEffectClass.ReadOnly);
    }

    [UnitTest]
    public void UrlImport_StillExecutesDirectly()
    {
        OperatorJourneyApproval.ForMutation("admin.import.upload-url", mutating: true)
            .Should().Be(OperationApprovalModel.None);
    }

    [UnitTest]
    public void EveryToolAcceptingLoadMode_ReportsDestructiveAndNonIdempotentHints()
    {
        var ingestAnnotations = new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).Describe().Annotations!;
        ingestAnnotations.DestructiveHint.Should().BeTrue();
        ingestAnnotations.IdempotentHint.Should().BeFalse();

        var loadModeDescriptors = AdminConnectImportOperationCatalog.Descriptors
            .Where(d => d.InputSchema.Any(p => string.Equals(p.Name, "loadMode", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        loadModeDescriptors.Select(d => d.OperationId)
            .Should().Contain(["admin.import.upload-url", "admin.import.upload", "admin.import.upload-object"]);

        foreach (var descriptor in loadModeDescriptors)
        {
            var annotations = new PublishedOperationTool(descriptor, "cat-loadmode", NullLogger.Instance).Describe().Annotations!;
            annotations.DestructiveHint.Should().Be(ingestAnnotations.DestructiveHint, $"{descriptor.OperationId} can replace rows");
            annotations.IdempotentHint.Should().Be(ingestAnnotations.IdempotentHint, $"{descriptor.OperationId} can append rows");
        }
    }

    [UnitTheory]
    [InlineData("admin.services.access-policy.set", """{"serviceName":"roads","allowAnonymous":true}""")]
    [InlineData("admin.layer.publish", """{"connectionId":"conn-1"}""")]
    public async Task Invoke_AgentGatedMutation_FilesProposalWithoutExecuting(string operationId, string arguments)
    {
        var descriptor = AdminApiOperationCatalog.Descriptors.Single(d => d.OperationId == operationId);
        var executor = new RecordingExecutor(operationId);
        var bridge = new CapturingProposalBridge();
        using var catalog = new OperationCatalog([new AdminApiOperationDescriptorProvider()], TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog, [executor],
            new AllowAllPolicyDecisionPoint(), TimeProvider.System, bridge);
        var tool = new PublishedOperationTool(descriptor, "cat-agent", NullLogger.Instance);
        var http = Context(dispatcher, authorization: ProposalAuthorization(), roles: ["admin", "agent"]);

        var result = await tool.InvokeAsync(http, Args(arguments), default);

        var content = result.StructuredContent!.Value;
        content.GetProperty("status").GetString().Should().Be("RequiresApproval");
        content.GetProperty("proposalId").GetString().Should().Be("proposal-6662");
        bridge.Calls.Should().Be(1);
        executor.SubmitCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Invoke_LayerPublishPreview_UsesNormalPolicySubmission()
    {
        const string operationId = "admin.layer.publish";
        var descriptor = AdminApiOperationCatalog.Descriptors.Single(d => d.OperationId == operationId);
        descriptor.Policy.SupportsDryRun.Should().BeTrue();
        var calls = 0;
        var invoker = new CapturingInvoker((request, context) =>
        {
            calls++;
            request.OperationId.Should().Be(operationId);
            request.DryRun.Should().BeTrue();
            context.Roles.Should().Contain("agent");
            return CompletedHandle(operationId);
        });
        var tool = new PublishedOperationTool(descriptor, "cat-agent", NullLogger.Instance);
        var http = Context(invoker, authorization: ProposalAuthorization(), roles: ["admin", "agent"]);

        var result = await tool.InvokeAsync(http, Args("""{"dryRun":true}"""), default);

        result.IsError.Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("status").GetString().Should().Be("Completed");
        calls.Should().Be(1);
    }
}
