// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.OperationsToolset;

// The headline agent loop through the real /mcp host: an agent asks for an analysis and gets a
// proposal, one person approves it, the job runs, the agent proposes publishing the result, the
// person approves that, and the result is a catalog layer the agent can query. Nothing runs or
// publishes before its approval.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Mcp)]
public sealed class AgentAnalysisToLayerJourneyTests
{
    private const string HonoluluPointWkb = "AQEAAAAFxY8xd7tjwHQkl/+QTjVA";

    private const string BufferPlan = $$$"""
        {"planId":"agent-buffer","steps":[{"stepId":"buffer","kind":"Geoprocess","processId":"geometry.buffer",
        "inputs":{"wkb":"{{{HonoluluPointWkb}}}","srid":"4326","distance":"0.001"}}],"outputs":["FeatureLayer"]}
        """;

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/access-policy")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task PublishResult_IsForSignedInUsers()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var jobId = await RunApprovedBufferAsync(host, mcp);
        var published = await PublishBufferAsync(host, mcp, jobId);

        await host.AllowAnonymousReadsAsync(published.ServiceName);

        var anonymous = await host.ReadLayerAnonymouslyAsync(published);
        anonymous.Should().Contain("error").And.NotContain("rings");
    }

    private static async Task<PublishedLayer> PublishBufferAsync(
        AgentJourneyHost host, McpJsonRpcClient mcp, string jobId)
    {
        var publish = await mcp.CallToolAsync("honua_publish_result", JsonElement.Parse(
            $$"""{"sourceId":"{{jobId}}","layerName":"Buffer","serviceName":"open-{{Guid.NewGuid():N}}","connectionId":"{{host.CatalogConnection}}"}"""));
        publish.GetProperty("summary").GetString().Should().Contain("requires sign-in");
        var proposalId = publish.GetProperty("proposalId").GetString()!;
        await host.ApproveCompletedAsync(proposalId);
        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        return new PublishedLayer(
            result["serviceName"], int.Parse(result["serviceLayerIndex"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task AgentAnalysis_ProposedApprovedRunPublished_IsReadableAsLayer()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);

        var jobId = await RunApprovedBufferAsync(host, mcp);

        var publish = await mcp.CallToolAsync("honua_publish_result", JsonElement.Parse(
            $$"""{"sourceId":"{{jobId}}","layerName":"Agent buffer","serviceName":"agent-buffer-{{Guid.NewGuid():N}}","connectionId":"{{host.CatalogConnection}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(publish);
        var publishProposalId = publish.GetProperty("proposalId").GetString()!;

        await host.ApproveCompletedAsync(publishProposalId);
        var result = await mcp.ReadApprovedResourceIdsAsync(publishProposalId);
        result.Should().ContainKey("serviceUri");
        var published = new PublishedLayer(
            result["serviceName"], int.Parse(result["serviceLayerIndex"], System.Globalization.CultureInfo.InvariantCulture));
        var layer = await mcp.CallToolAsync("honua_query_features", JsonElement.Parse(
            $$"""{"serviceId":"{{published.ServiceName}}","serviceLayerIndex":{{published.LayerIndex}},"outSrid":4326}"""));
        var feature = layer.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        var geometry = feature.GetProperty("geometry");
        geometry.GetProperty("type").GetString().Should().BeOneOf("Polygon", "MultiPolygon");
        var vertex = FirstVertex(geometry.GetProperty("coordinates"));
        vertex.Longitude.Should().BeApproximately(-157.8583, 0.01, "the result keeps the producer's CRS");
        vertex.Latitude.Should().BeApproximately(21.3069, 0.01, "the result keeps the producer's CRS");
        var anonymous = await host.ReadLayerAnonymouslyAsync(published);
        anonymous.Should().NotContain("rings", "a published analysis result is never publicly readable by default");
        anonymous.Should().Contain("error", "a published analysis result is never publicly readable by default");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PublishResult_ApprovedByAPersonWhosePublishesNeedApproval_PublishesTheLayerOnOneApproval()
    {
        await using var host = await AgentJourneyHost.StartAsync(new Dictionary<string, string>
        {
            ["Operations:Policy:Enabled"] = "true",
            ["Operations:Policy:Rules:0:OperationId"] = "service.publish",
            ["Operations:Policy:Rules:0:Role"] = "admin",
            ["Operations:Policy:Rules:0:Decision"] = "RequireApproval",
            ["Operations:Policy:Rules:0:Reason"] = "administrators' publishes are reviewed",
        });
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var jobId = await RunApprovedBufferAsync(host, mcp);
        var proposalId = await ProposePublishAsync(host, mcp, jobId);

        await host.ApproveCompletedAsync(proposalId);

        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        var layer = await mcp.CallToolAsync("honua_query_features", JsonElement.Parse(
            $$"""{"serviceId":"{{result["serviceName"]}}","serviceLayerIndex":{{result["serviceLayerIndex"]}},"outSrid":4326}"""));
        layer.GetProperty("features").EnumerateArray().Should().ContainSingle("one approval covers both the import and the publish");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [SecurityTest]
    public async Task AgentToolCall_SubmittedOutsideItsTool_IsRefusedWithoutProposal()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var proposalsBefore = await host.CountProposalsAsync();

        using var submission = new StringContent(
            """{"parameters":{"toolName":"honua_cancel_job","arguments":"{\"jobId\":\"someone-elses-job\"}"}}""",
            Encoding.UTF8, "application/json");
        using var response = await agent.PostAsync("/api/v1/operations/agent.tool-call/submit", submission);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("proposal-", "a tool call is proposed only through the tool, which checks the caller first");
        (await host.CountProposalsAsync()).Should().Be(proposalsBefore, body);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestDataset_ApprovedProposal_ReportsTheIngestedTableToTheAgent()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var proposalId = await ProposeIngestAsync(mcp, $"agentingest{Guid.NewGuid():N}");

        await host.ApproveCompletedAsync(proposalId);
        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        result.Should().ContainKey("table");
        result["rowCount"].Should().Be("1");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task IngestDataset_LargeApprovedProposal_StatusStaysSmallAndNamesTheTable()
    {
        const int MaxProposalStatusBytes = 16 * 1024;
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var geoJson = JsonSerializer.Serialize(PointCollectionGeoJson(featureCount: 700));
        var ingest = await mcp.CallToolAsync("honua_ingest_dataset", JsonElement.Parse(
            $$"""{"format":"geojson","data":{{geoJson}},"datasetName":"agentingest{{Guid.NewGuid():N}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(ingest);
        Encoding.UTF8.GetByteCount(ingest.GetRawText()).Should().BeLessThanOrEqualTo(MaxProposalStatusBytes);
        var proposalId = ingest.GetProperty("proposalId").GetString()!;

        await host.ApproveCompletedAsync(proposalId);

        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        result.Should().ContainKey("table");
        var status = await mcp.ReadResourceAsync($"honua://proposals/{proposalId}");
        Encoding.UTF8.GetByteCount(status.GetRawText()).Should().BeLessThanOrEqualTo(MaxProposalStatusBytes);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PublishService_ApprovedProposal_ReportsTheServiceAndLayerToTheAgent()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var ingestProposalId = await ProposeIngestAsync(mcp, $"agentpublish{Guid.NewGuid():N}");
        await host.ApproveCompletedAsync(ingestProposalId);
        var ingested = await mcp.ReadApprovedResourceIdsAsync(ingestProposalId);

        var publish = await mcp.CallToolAsync("honua_publish_service", JsonElement.Parse(
            $$"""{"connectionId":"{{host.CatalogConnection}}","schema":"{{ingested["schema"]}}","table":"{{ingested["table"]}}","layerName":"Agent table","serviceName":"agent-table-{{Guid.NewGuid():N}}"}"""));
        publish.GetProperty("status").GetString().Should().Be("RequiresApproval", publish.GetRawText());
        var proposalId = publish.GetProperty("proposalId").GetString()!;
        publish.GetProperty("nextStep").GetString().Should().Contain($"honua://proposals/{proposalId}");

        await host.ApproveCompletedAsync(proposalId);

        var result = await mcp.ReadApprovedResourceIdsAsync(proposalId);
        result.Should().ContainKeys("serviceName", "serviceLayerIndex", "storageLayerId");
    }

    private static string PointCollectionGeoJson(int featureCount)
    {
        var features = Enumerable.Range(0, featureCount).Select(index => FormattableString.Invariant(
            $$$"""{"type":"Feature","properties":{"name":"Point {{{index}}}","note":"inline agent data"},"geometry":{"type":"Point","coordinates":[{{{-157.86 + (index * 0.0001):F6}}},{{{21.31 + (index * 0.0001):F6}}}]}}"""));
        return """{"type":"FeatureCollection","features":[""" + string.Join(',', features) + "]}";
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task IngestDataset_ApprovedForAnAgentWhoseCeilingExcludesImport_IsRefusedAndWritesNoTable()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var datasetName = $"agentingest{Guid.NewGuid():N}";
        var proposalId = await ProposeIngestAsync(new McpJsonRpcClient(agent), datasetName);
        await host.LimitProposerAsync(proposalId, ["agent.tool-call"]);

        await host.ApproveRefusedAsync(proposalId, StagedImportOperation.ImportOperationId);

        (await host.CountTablesNamedAsync(datasetName)).Should().Be(0, "a refused replay writes nothing");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task PublishResult_ApprovedForAnAgentWhoseCeilingExcludesPublish_IsRefusedBeforeAnyImport()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var jobId = await RunApprovedBufferAsync(host, mcp);
        var proposalId = await ProposePublishAsync(host, mcp, jobId);
        await host.LimitProposerAsync(proposalId, ["agent.tool-call", StagedImportOperation.ImportOperationId]);
        var importsBefore = await host.CountResultImportsAsync();

        await host.ApproveRefusedAsync(proposalId, "service.publish");

        (await host.CountResultImportsAsync()).Should().Be(importsBefore, "no result table is imported before the checks pass");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task PublishResult_ByAnAgentThatIsNotTheSourceJobsSubmitter_IsRefusedBeforeAnyoneIsAsked()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var owner = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var jobId = await host.SubmitOgcBufferAsync(owner, HonoluluPointWkb);
        (await new McpJsonRpcClient(owner).WaitForJobAsync(jobId)).Should().Be("Succeeded");
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var proposalsBefore = await host.CountProposalsAsync();

        var propose = () => ProposePublishAsync(host, new McpJsonRpcClient(agent), jobId);

        (await propose.Should().ThrowAsync<Xunit.Sdk.XunitException>()).WithMessage("*No proposal was filed*");
        (await host.CountProposalsAsync()).Should().Be(proposalsBefore);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task IngestDataset_WhereOperatorsDenyImports_ApprovingTheToolCallImportsNothing()
    {
        await using var host = await AgentJourneyHost.StartAsync(ImportPolicy("Deny"));
        using var proposer = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);

        await AssertApprovedIngestRefusedAsync(host, proposer);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task IngestDataset_WhereOperatorsRequireTheirOwnApprovalForAgentImports_ApprovingTheToolCallImportsNothing()
    {
        await using var host = await AgentJourneyHost.StartAsync(
            new Dictionary<string, string>(ImportPolicy("RequireApproval")) { ["Operations:Policy:Rules:0:Role"] = "agent" });
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);

        await AssertApprovedIngestRefusedAsync(host, agent);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ProposingCall_ThatCanOnlyFail_IsRefusedBeforeAnyoneIsAsked()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(agent);
        var imported = $"existing{Guid.NewGuid():N}";
        await host.ApproveCompletedAsync(await ProposeIngestAsync(mcp, imported));
        var proposalsBefore = await host.CountProposalsAsync();

        var existingTable = () => ProposeIngestAsync(mcp, imported);
        var brokenGeoJson = () => mcp.CallToolAsync("honua_ingest_dataset", JsonElement.Parse(
            """{"format":"geojson","data":"{\"type\":\"FeatureCollection\",\"features\":[","datasetName":"brokenjson"}"""));
        var csvWithoutItsColumns = () => mcp.CallToolAsync("honua_ingest_dataset", JsonElement.Parse(
            """{"format":"csv","data":"name,x,y\nHonolulu,-157.86,21.31","datasetName":"wrongcolumns","longitudeColumn":"lon","latitudeColumn":"lat"}"""));
        var mapWithAWrongSlug = () => mcp.CallToolAsync("honua_publish_map", JsonElement.Parse(
            """{"title":"Parcels","routeSlug":"Not A Slug"}"""));

        await existingTable.Should().ThrowAsync<Xunit.Sdk.XunitException>();
        await brokenGeoJson.Should().ThrowAsync<Xunit.Sdk.XunitException>();
        await csvWithoutItsColumns.Should().ThrowAsync<Xunit.Sdk.XunitException>();
        await mapWithAWrongSlug.Should().ThrowAsync<Xunit.Sdk.XunitException>();
        (await host.CountProposalsAsync()).Should().Be(proposalsBefore, "nobody is asked to approve a call that can only fail");
    }

    private static Dictionary<string, string> ImportPolicy(string decision) => new()
    {
        ["Operations:Policy:Enabled"] = "true",
        ["Operations:Policy:Rules:0:OperationId"] = StagedImportOperation.ImportOperationId,
        ["Operations:Policy:Rules:0:Decision"] = decision,
        ["Operations:Policy:Rules:0:Reason"] = "operators govern imports",
    };

    private static async Task AssertApprovedIngestRefusedAsync(AgentJourneyHost host, HttpClient proposer)
    {
        var datasetName = $"governedingest{Guid.NewGuid():N}";
        var proposalId = await ProposeIngestAsync(new McpJsonRpcClient(proposer), datasetName);

        await host.ApproveRefusedAsync(proposalId, StagedImportOperation.ImportOperationId);

        (await host.CountTablesNamedAsync(datasetName)).Should().Be(0, "approving the tool call cannot bypass the deployment's policy");
    }

    private static async Task<string> RunApprovedBufferAsync(AgentJourneyHost host, McpJsonRpcClient mcp)
    {
        var proposed = await mcp.CallToolAsync("honua_execute_plan", JsonElement.Parse(
            $$"""{"plan":{{BufferPlan}},"idempotencyKey":"agent-journey-buffer-{{Guid.NewGuid():N}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(proposed);
        var executeProposalId = proposed.GetProperty("proposalId").GetString()!;
        (await host.CountJobsAsync()).Should().Be(0, "a proposal must not start the job");

        await host.ApproveAsync(executeProposalId);
        var jobId = await mcp.ReadApprovedJobIdAsync(executeProposalId);
        (await mcp.WaitForJobAsync(jobId)).Should().Be("Succeeded");
        return jobId;
    }

    private static async Task<string> ProposePublishAsync(AgentJourneyHost host, McpJsonRpcClient mcp, string jobId)
    {
        var publish = await mcp.CallToolAsync("honua_publish_result", JsonElement.Parse(
            $$"""{"sourceId":"{{jobId}}","layerName":"Buffer","serviceName":"governed-buffer-{{Guid.NewGuid():N}}","connectionId":"{{host.CatalogConnection}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(publish);
        return publish.GetProperty("proposalId").GetString()!;
    }

    internal static async Task<string> ProposeIngestAsync(McpJsonRpcClient mcp, string datasetName)
    {
        var geoJson = JsonSerializer.Serialize(
            """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"Honolulu"},"geometry":{"type":"Point","coordinates":[-157.86,21.31]}}]}""");
        var ingest = await mcp.CallToolAsync("honua_ingest_dataset", JsonElement.Parse(
            $$"""{"format":"geojson","data":{{geoJson}},"datasetName":"{{datasetName}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(ingest);
        return ingest.GetProperty("proposalId").GetString()!;
    }

    private static (double Longitude, double Latitude) FirstVertex(JsonElement coordinates)
    {
        while (coordinates[0].ValueKind == JsonValueKind.Array)
        {
            coordinates = coordinates[0];
        }

        return (coordinates[0].GetDouble(), coordinates[1].GetDouble());
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PublishResult_InlineAnalysisArtifact_ReturnsProposalNotMaterializationRefusal()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var owner = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var jobId = await host.SubmitOgcBufferAsync(owner, HonoluluPointWkb);
        var mcp = new McpJsonRpcClient(owner);
        (await mcp.WaitForJobAsync(jobId)).Should().Be("Succeeded");

        var publish = await mcp.CallToolAsync("honua_publish_result", JsonElement.Parse(
            $$"""{"sourceId":"{{jobId}}","layerName":"Buffer","serviceName":"ogc-buffer-{{Guid.NewGuid():N}}","connectionId":"{{host.CatalogConnection}}"}"""));

        AgentJourneyAssertions.ShouldBeProposal(publish);
    }
}
