// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Grounding.Abstractions;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Security.Claims;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpToolDescriptionTeachingTests
{
    private static readonly IGeoprocessingJobService JobService = Substitute.For<IGeoprocessingJobService>();
    private static readonly IGroundingService GroundingService = Substitute.For<IGroundingService>();

    private static string ExecutePlanDescription =>
        new ExecutePlanTool(JobService, NullLogger<ExecutePlanTool>.Instance).Describe().Description;

    private static string ResolveEntityDescription =>
        new ResolveEntityTool(JobService, NullLogger<ResolveEntityTool>.Instance).Describe().Description;

    private static string GroundCandidatesDescription =>
        new GroundCandidatesTool(GroundingService, JobService, NullLogger<GroundCandidatesTool>.Instance)
            .Describe().Description;

    private static string ClarifyIntentDescription =>
        new ClarifyIntentTool(GroundingService, JobService, NullLogger<ClarifyIntentTool>.Instance)
            .Describe().Description;

    private static string ValidatePlanDescription =>
        new ValidatePlanTool(JobService, NullLogger<ValidatePlanTool>.Instance).Describe().Description;

    private static string DryRunPlanDescription =>
        new DryRunPlanTool(JobService, NullLogger<DryRunPlanTool>.Instance).Describe().Description;

    // -------------------------------------------------------------------
    // Item 1: the execute->poll->results->publish loop, taught where agents
    // look (the execute_plan tool description in tools/list).
    // -------------------------------------------------------------------

    [UnitTest]
    public void ExecutePlanDescription_TeachesThePollResultsPublishLoop()
    {
        var description = ExecutePlanDescription;

        description.Should().Contain("jobId");
        description.Should().Contain(ListJobsTool.ToolName);
        description.Should().Contain(GetJobResultsTool.ToolName);
        description.Should().Contain("Succeeded").And.Contain("Failed").And.Contain("Cancelled");
        description.Should().Contain("honua://jobs/{jobId}");
        description.Should().Contain("resources/read");
        description.Should().Contain("terminal");
        description.Should().Contain("honua://jobs/{jobId}/results");
        description.Should().Contain("honua_publish_result");
    }

    // -------------------------------------------------------------------
    // Item 2: when-to-use routing for the two NL-entry tools + the clarify
    // continuation + the two pre-flight one-liners.
    // -------------------------------------------------------------------

    [UnitTest]
    public void ResolveEntityDescription_RoutesToLayerLookup()
    {
        var description = ResolveEntityDescription;

        description.Should().Contain("NAME");
        description.Should().Contain("layer references");
        description.Should().Contain("find a layer");
    }

    [UnitTest]
    public void GroundCandidatesDescription_RoutesToGoalExploration()
    {
        var description = GroundCandidatesDescription;

        description.Should().Contain("GOAL");
        description.Should().Contain("workflow family");
        description.Should().Contain("explore what is possible before planning");
    }

    [UnitTest]
    public void ClarifyIntentDescription_RoutesToGroundingContinuation_AndDocumentsIntentIdProvenance()
    {
        var description = ClarifyIntentDescription;

        description.Should().Contain("honua_ground_candidates");
        description.Should().Contain("intentId");
    }

    [UnitTest]
    public void ValidatePlanDescription_StatesReturnsAndPreFlightPairing()
    {
        var description = ValidatePlanDescription;

        description.Should().Contain("violations[]");
        description.Should().Contain("warnings[]");
        description.Should().Contain("pre-flight");
        description.Should().Contain("honua_dry_run_plan");
    }

    [UnitTest]
    public void DryRunPlanDescription_StatesEstimatesAndPreFlightPairing()
    {
        var description = DryRunPlanDescription;

        description.Should().Contain("estimatedDurationSeconds");
        description.Should().Contain("sideEffects");
        description.Should().Contain("without executing");
        description.Should().Contain("honua_validate_plan");
    }

    // -------------------------------------------------------------------
    // Item 4: Geoprocess plan steps name the valid processIds (sourced from the
    // process catalog registry) and point agents at honua://catalog/processes.
    // -------------------------------------------------------------------

    [UnitTest]
    public void ProcessIdNames_AreSourcedFromTheBuiltInProcessCatalog()
    {
        var catalogIds = new BuiltInProcessCatalog()
            .ListProcesses()
            .Select(process => process.ProcessId)
            .ToArray();

        McpToolSchemas.ProcessIdNames.Should().BeEquivalentTo(catalogIds);
        McpToolSchemas.ProcessIdNames.Should().Contain("geometry.buffer");
    }

    [UnitTest]
    public void ExecutePlanSchema_ProcessIdAndInputs_DocumentCatalogDiscovery()
    {
        var jobCallableIds = new BuiltInProcessCatalog()
            .ListProcesses()
            .Where(ProcessExecutionEligibility.IsJobCallable)
            .Select(process => process.ProcessId)
            .ToArray();

        AssertPlanStepDocumentsCatalog(McpToolSchemas.ExecutePlanArgumentSchema, jobCallableIds);
        ExtractProcessIdExamples(McpToolSchemas.ExecutePlanArgumentSchema)
            .Should().NotContain(["analytics.cluster", "source.geojson"]);
        ExtractProcessIdDescription(McpToolSchemas.ExecutePlanArgumentSchema)
            .Should().Contain("executionKind=Job")
            .And.Contain("supportedExecutionModes includes Async");
    }

    [UnitTest]
    public void PlanArgumentSchema_ProcessIdAndInputs_DocumentCatalogDiscovery()
    {
        AssertPlanStepDocumentsCatalog(McpToolSchemas.PlanArgumentSchema, McpToolSchemas.ProcessIdNames);
        ExtractProcessIdDescription(McpToolSchemas.PlanArgumentSchema)
            .Should().Contain("closed set advertised by the honua://catalog/processes resource")
            .And.NotContain("executionKind=Job");
    }

    [UnitTheory]
    [InlineData("dataset.stage.preview")]
    [InlineData("dataset.stage.import")]
    public void StagedImportTargetDescription_TeachesCallerSelectedReplayLabel(string operationId)
    {
        var description = McpInputDescriptions.Describe(operationId, "targetId", string.Empty);

        description.Should().Contain("Caller-supplied").And.Contain("replay");
        description.Should().NotContain(GetJobResultsTool.ToolName);
    }

    private static void AssertPlanStepDocumentsCatalog(
        JsonElement planSchema,
        IEnumerable<string> expectedProcessIds)
    {
        var stepProperties = planSchema
            .GetProperty("properties").GetProperty("plan")
            .GetProperty("properties").GetProperty("steps")
            .GetProperty("items").GetProperty("properties");

        var processId = stepProperties.GetProperty("processId");
        processId.GetProperty("description").GetString().Should().Contain("honua://catalog/processes");

        var examples = ExtractProcessIdExamples(planSchema);
        examples.Should().Contain("geometry.buffer");
        examples.Should().BeEquivalentTo(expectedProcessIds);

        var inputs = stepProperties.GetProperty("inputs");
        var inputsDescription = inputs.GetProperty("description").GetString();
        inputsDescription.Should().Contain("string-encoded");
        inputsDescription.Should().Contain("honua://catalog/processes");
    }

    [UnitTest]
    public async Task ValidatePlan_UsesSameApprovalDecisionAsExecutePlan()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = true, RequiresApproval = false });
        var tool = new ValidatePlanTool(jobService, NullLogger<ValidatePlanTool>.Instance);
        using var doc = JsonDocument.Parse("""{"plan":{"planId":"p1","intentId":"i1","steps":[]}}""");

        var agentContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "agent"), new Claim(ClaimTypes.Role, AgentPrincipal.AgentGrant)],
                "ApiKey")),
        };
        var agentResult = await tool.InvokeAsync(agentContext, doc.RootElement.Clone(), CancellationToken.None);
        agentResult.StructuredContent!.Value.GetProperty("requiresApproval").GetBoolean()
            .Should().Be(McpCentralApprovalGate.RequiresHumanApproval(agentContext, McpToolSideEffectClass.MutatesState))
            .And.BeTrue();

        var humanContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "Console")),
        };
        var humanResult = await tool.InvokeAsync(humanContext, doc.RootElement.Clone(), CancellationToken.None);
        humanResult.StructuredContent!.Value.GetProperty("requiresApproval").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    public void EveryProposingLifecycleTool_NamesTheApprovalStep()
    {
        var catalog = Substitute.For<IProcessCatalog>();
        IMcpTool[] tools =
        [
            new ExecutePlanTool(JobService, NullLogger<ExecutePlanTool>.Instance),
            new StartProcessTool(JobService, catalog, NullLogger<StartProcessTool>.Instance),
            new CancelJobTool(JobService, NullLogger<CancelJobTool>.Instance),
            new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance),
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            new PublishResultTool(JobService, NullLogger<PublishResultTool>.Instance),
            new PublishServiceTool(NullLogger<PublishServiceTool>.Instance),
            new PublishMapTool(NullLogger<PublishMapTool>.Instance),
        ];

        foreach (var tool in tools)
        {
            tool.Describe().Description.Should().Contain("proposal", $"{tool.Name} must explain that it files a proposal")
                .And.Contain("approve", $"{tool.Name} must name the human approval step");
        }
    }

    private static string?[] ExtractProcessIdExamples(JsonElement planSchema)
        => planSchema
            .GetProperty("properties").GetProperty("plan")
            .GetProperty("properties").GetProperty("steps")
            .GetProperty("items").GetProperty("properties")
            .GetProperty("processId").GetProperty("examples")
            .EnumerateArray()
            .Select(x => x.GetString())
            .ToArray();

    private static string ExtractProcessIdDescription(JsonElement planSchema)
        => planSchema
            .GetProperty("properties").GetProperty("plan")
            .GetProperty("properties").GetProperty("steps")
            .GetProperty("items").GetProperty("properties")
            .GetProperty("processId").GetProperty("description")
            .GetString()!;
}
