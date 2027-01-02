// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.Grounding;
using Honua.Ai.Protocols.Mcp.Location;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.SceneTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Jobs;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Trait("Category", "Unit")]
[Trait("Tier", "Fast")]
public sealed partial class McpToolResultContractTests
{
    private static readonly Dictionary<Type, JsonTypeInfo> ResultTypes = new()
    {
        [typeof(AlertEventsTool)] = ObservabilityJsonContext.Default.ObservabilityAlertEventPageResponse,
        [typeof(ApplyStylePresetTool)] = MapToolJsonContext.Default.McpApplyStylePresetOutput,
        [typeof(CancelJobTool)] = McpJsonContext.Default.McpCancelJobOutput,
        [typeof(ClarifyIntentTool)] = GroundingJsonContext.Default.McpGroundingOutput,
        [typeof(DeployOperationsTool)] = DeployControlJsonContext.Default.DeployOperationListResponse,
        [typeof(DescribeLayerTool)] = MapToolJsonContext.Default.McpDescribeLayerOutput,
        [typeof(DiagnoseJobTool)] = ConsoleJobJsonContext.Default.McpJobDiagnosis,
        [typeof(DryRunPlanTool)] = McpJsonContext.Default.McpDryRunOutput,
        [typeof(ExecutePlanTool)] = McpJsonContext.Default.McpExecuteOutput,
        [typeof(GeocodeAddressesTool)] = LocationJsonContext.Default.McpGeocodeAddressesOutput,
        [typeof(GeocodeTool)] = LocationJsonContext.Default.McpGeocodeOutput,
        [typeof(GetJobResultsTool)] = McpJsonContext.Default.McpJobResultsResource,
        [typeof(GetStyleTool)] = MapToolJsonContext.Default.McpGetStyleOutput,
        [typeof(GroundCandidatesTool)] = GroundingJsonContext.Default.McpGroundingOutput,
        [typeof(IngestDatasetTool)] = McpJsonContext.Default.McpIngestDatasetOutput,
        [typeof(IngestJobArtifactTool)] = McpJsonContext.Default.McpIngestJobArtifactOutput,
        [typeof(JobEvidenceTool)] = ConsoleJobJsonContext.Default.McpJobEvidence,
        [typeof(ListCapabilitiesTool)] = DiscoveryJsonContext.Default.McpListCapabilitiesOutput,
        [typeof(GetImportReportTool)] = McpOperatorReadOutputJsonContext.Default.McpImportReportDto,
        [typeof(ListImportsTool)] = McpOperatorReadOutputJsonContext.Default.McpImportListDto,
        [typeof(ListJobsTool)] = ListJobsJsonContext.Default.McpListJobsOutput,
        [typeof(ListLayersTool)] = MapToolJsonContext.Default.McpListLayersOutput,
        [typeof(ListProposalsTool)] = McpOperatorReadOutputJsonContext.Default.McpProposalListDto,
        [typeof(OperateEventsTool)] = ObservabilityJsonContext.Default.OperateEventPageResponse,
        [typeof(OpsEventsTool)] = OpsObservabilityJsonContext.Default.OpsStoredEventListResponse,
        [typeof(OpsFindingsTool)] = OpsObservabilityJsonContext.Default.OpsFindingsListResponse,
        [typeof(OpsHealthTool)] = OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse,
        [typeof(OpsRecentErrorsTool)] = ObservabilityJsonContext.Default.OpsRecentErrorsResponse,
        [typeof(PlatformReleaseStatusTool)] = DeployControlJsonContext.Default.DeployPreflightPlatformRelease,
        [typeof(ProposeDeployOperationTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(ProposeDeployPlanTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(ProposeFindingTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(ProposeMetadataReleaseTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(ProposePlatformReleaseConvergenceTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(ProposeRollbackTool)] = McpJsonContext.Default.McpProposeOperationOutput,
        [typeof(PublishMapTool)] = McpJsonContext.Default.McpPublishMapOutput,
        [typeof(PublishResultTool)] = McpJsonContext.Default.McpPublishResultOutput,
        [typeof(PublishServiceTool)] = McpJsonContext.Default.McpPublishServiceOutput,
        [typeof(PublishedOperationTool)] = McpJsonContext.Default.McpOperationToolOutput,
        [typeof(QueryFeaturesTool)] = MapToolJsonContext.Default.McpQueryFeaturesOutput,
        [typeof(RenderMapTool)] = MapToolJsonContext.Default.McpRenderMapOutput,
        [typeof(ResolveEntityTool)] = DiscoveryJsonContext.Default.McpResolveEntityOutput,
        [typeof(RouteTool)] = LocationJsonContext.Default.McpRouteOutput,
        [typeof(SceneGetTool)] = SceneToolJsonContext.Default.McpSceneMetadataOutput,
        [typeof(SceneListTool)] = SceneToolJsonContext.Default.McpSceneListOutput,
        [typeof(SceneResolveTool)] = SceneToolJsonContext.Default.McpSceneResolveOutput,
        [typeof(SearchStacCatalogTool)] = McpJsonContext.Default.McpSearchStacOutput,
        [typeof(StartProcessTool)] = McpJsonContext.Default.McpStartProcessOutput,
        [typeof(SupportedOperationKindsTool)] = McpJsonContext.Default.McpSupportedOperationKindsOutput,
        [typeof(ValidatePlanTool)] = McpJsonContext.Default.McpValidatePlanOutput,
    };

    // The query tool builds each feature as a JSON node, so the result type cannot say which members a feature has.
    private const string HandBuiltFeatureMembers = "$.features[0].attributes is required but absent";

    public static TheoryData<string> ToolTypes => [.. ResultTypes.Keys.Select(type => type.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public void ResultTypes_CoverEveryTool()
    {
        var tools = new[] { typeof(IMcpTool).Assembly, typeof(Program).Assembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IMcpTool)));

        ResultTypes.Keys.Should().BeEquivalentTo(tools);
    }

    [Theory]
    [MemberData(nameof(ToolTypes))]
    public void Result_WithEveryOptionalValueMissing_MatchesTheDeclaredOutputSchema(string toolType)
        => AssertMatchesSchema(toolType, SampleContent.RequiredOnly);

    [Theory]
    [MemberData(nameof(ToolTypes))]
    public void Result_WithEveryValuePresent_MatchesTheDeclaredOutputSchema(string toolType)
        => AssertMatchesSchema(toolType, SampleContent.Everything);

    private static void AssertMatchesSchema(string toolType, SampleContent content)
    {
        var (tool, resultType) = ResultTypes.Single(entry => entry.Key.Name == toolType);
        var payload = JsonSerializer.SerializeToElement(JsonContractSample.Create(resultType.Type, content), resultType);

        JsonSchemaShape.Violations(DeclaredOutputSchema(tool), payload)
            .Where(violation => tool != typeof(QueryFeaturesTool) || violation != HandBuiltFeatureMembers)
            .Should().BeEmpty(
            $"an MCP client that validates results rejects the whole {toolType} call; payload: {payload}");
    }

    private static JsonElement DeclaredOutputSchema(Type tool)
        => tool == typeof(PublishedOperationTool)
            ? McpToolOutputSchemas.OperationToolOutputSchema
            : ((IMcpTool)RuntimeHelpers.GetUninitializedObject(tool)).Describe().OutputSchema!.Value;
}
