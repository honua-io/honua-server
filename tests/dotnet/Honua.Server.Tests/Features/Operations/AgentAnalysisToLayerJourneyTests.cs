// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [SecurityTest]
    public async Task PublishResult_ApprovedForAnAgentThatIsNotTheSourceJobsSubmitter_IsRefusedAndCopiesNothing()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var owner = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var jobId = await host.SubmitOgcBufferAsync(owner, HonoluluPointWkb);
        (await new McpJsonRpcClient(owner).WaitForJobAsync(jobId)).Should().Be("Succeeded");
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(host.Fixture);
        var proposalId = await ProposePublishAsync(host, new McpJsonRpcClient(agent), jobId);
        var importsBefore = await host.CountResultImportsAsync();

        await host.ApproveRefusedAsync(proposalId, jobId);

        (await host.CountResultImportsAsync()).Should().Be(importsBefore, "the agent's access to the source job is re-established before anything is copied");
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

    private static async Task<string> ProposeIngestAsync(McpJsonRpcClient mcp, string datasetName)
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

internal static class AgentJourneyAssertions
{
    public static void ShouldBeProposal(JsonElement structured)
    {
        var text = structured.GetRawText();
        structured.TryGetProperty("isError", out _).Should().BeFalse(text);
        structured.GetProperty("proposalId").GetString().Should().NotBeNullOrWhiteSpace(text);
        structured.GetProperty("status").GetString().Should().BeOneOf(["AwaitingApproval", "RequiresApproval"], text);
    }
}

internal sealed record PublishedLayer(string ServiceName, int LayerIndex);

internal sealed class AgentJourneyHost : IAsyncDisposable
{
    private AgentJourneyHost(WebAppFixture fixture, Guid catalogConnection)
    {
        Fixture = fixture;
        CatalogConnection = catalogConnection;
    }

    public WebAppFixture Fixture { get; }

    public Guid CatalogConnection { get; }

    public static Task<AgentJourneyHost> StartAsync() => StartAsync(new Dictionary<string, string>());

    public static async Task<AgentJourneyHost> StartAsync(IReadOnlyDictionary<string, string> settings)
    {
        var fixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                foreach (var (key, value) in settings)
                {
                    builder.UseSetting(key, value);
                }

                builder.UseSetting("Public:BaseUrl", "http://localhost");
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services => services.AddJobWorker());
        await PostgresJobHost.StartAsync(fixture);
        await JobArtifactImportReceipts.InstallAsync(fixture);
        await Honua.Server.Tests.Admin.McpPublicationFixtureSetup.InstallPromotionStoresAsync(fixture);
        return new AgentJourneyHost(fixture, await CatalogPublishConnection.CreateAsync(fixture, nameof(AgentJourneyHost)));
    }

    public async Task<long> CountJobsAsync()
    {
        var store = Fixture.Services.GetRequiredService<IExecutionJobStore>();
        var page = await store.QueryAsync(new ExecutionJobQuery());
        return page.Items.Count;
    }

    public async Task<int> CountProposalsAsync()
    {
        var proposals = await Fixture.Services.GetRequiredService<IOperationProposalStore>().ListActiveAsync();
        return proposals.Count;
    }

    public async Task ApproveAsync(string proposalId)
        => (await HumanApprovedOperation.ApproveAsync(Fixture, proposalId)).Should().BeOneOf("Submitted", "Succeeded");

    public async Task ApproveCompletedAsync(string proposalId)
    {
        var status = await HumanApprovedOperation.ApproveAsync(Fixture, proposalId);
        var proposal = await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        status.Should().Be("Succeeded", JsonSerializer.Serialize(proposal));
    }

    public async Task ApproveRefusedAsync(string proposalId, string refusalSubject)
    {
        var status = await HumanApprovedOperation.ApproveAsync(Fixture, proposalId);
        var proposal = JsonSerializer.Serialize(
            await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId));
        status.Should().Be("Failed", proposal);
        proposal.Should().Contain(refusalSubject, "the refusal names what the agent may not do");
    }

    // Narrows the proposing agent to the listed operations after it proposed, before anyone approves.
    public async Task LimitProposerAsync(string proposalId, IReadOnlyList<string> allowedOperationIds)
    {
        var proposal = await Fixture.Services.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        await Fixture.Services.GetRequiredService<IAgentAuthorityStore>().SetAsync(new AgentAuthorityCeiling
        {
            TenantId = proposal!.TenantId,
            PrincipalId = proposal.RequestedBy!,
            AllowedOperationIds = allowedOperationIds,
            MaximumBlastRadius = Enum.GetValues<OperationBlastRadiusClass>().Max(),
            MaximumSideEffect = Enum.GetValues<OperationSideEffectClass>().Max(),
        });
    }

    public Task<long> CountTablesNamedAsync(string name)
        => CountAsync("SELECT count(*) FROM information_schema.tables WHERE table_name ILIKE '%' || @name || '%'",
            new NpgsqlParameter("name", name));

    public Task<long> CountResultImportsAsync()
    {
        var schema = Fixture.Services.GetRequiredService<IConfiguration>()["Database:Schema"] ?? "honua";
        return CountAsync($"SELECT count(*) FROM \"{schema}\".job_artifact_import_receipt");
    }

    private async Task<long> CountAsync(string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(Fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task<string> ReadLayerAnonymouslyAsync(PublishedLayer layer)
    {
        using var anonymous = Fixture.CreateClient();
        using var response = await anonymous.GetAsync(
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.LayerIndex}/query?where=1%3D1&returnGeometry=true&f=json");
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    public async Task<string> SubmitOgcBufferAsync(HttpClient owner, string wkb)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/processes/processes/geometry.buffer/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(
            $$$"""{"response":"document","inputs":{"wkb":"{{{wkb}}}","srid":4326,"distance":0.001}}""",
            Encoding.UTF8, "application/json");
        using var submit = await owner.SendAsync(request);
        var body = await submit.Content.ReadAsStringAsync();
        submit.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("jobID").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        await CatalogPublishConnection.DeleteAsync(Fixture, CatalogConnection);
        await Fixture.DisposeAsync();
    }
}

internal sealed class McpJsonRpcClient(HttpClient client)
{
    private int _nextId;

    public async Task<JsonElement> CallToolAsync(string name, JsonElement arguments)
    {
        var root = await SendAsync("tools/call", new { name, arguments });
        var result = root.GetProperty("result");
        var structured = result.GetProperty("structuredContent").Clone();
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
        {
            throw new Xunit.Sdk.XunitException($"{name} returned an error: {result.GetRawText()}");
        }

        return structured;
    }

    public async Task<JsonElement> ReadResourceAsync(string uri)
    {
        var root = await SendAsync("resources/read", new { uri });
        var text = root.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public async Task<string> ReadApprovedJobIdAsync(string proposalId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var proposal = await ReadResourceAsync($"honua://proposals/{proposalId}");
            if (proposal.TryGetProperty("executionOperationId", out var jobId) && jobId.GetString() is { Length: > 0 } id)
            {
                return id;
            }

            DateTimeOffset.UtcNow.Should().BeBefore(deadline, proposal.GetRawText());
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadApprovedResourceIdsAsync(string proposalId)
    {
        var proposal = await ReadResourceAsync($"honua://proposals/{proposalId}");
        proposal.GetProperty("status").GetString().Should().Be("Succeeded", proposal.GetRawText());
        proposal.TryGetProperty("resourceIds", out var resourceIds).Should().BeTrue(proposal.GetRawText());
        resourceIds.ValueKind.Should().Be(JsonValueKind.Object, proposal.GetRawText());
        return resourceIds.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.GetString()!);
    }

    public async Task<string> WaitForJobAsync(string jobId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var job = await ReadResourceAsync($"honua://jobs/{jobId}");
            var status = job.GetProperty("status").GetString()!;
            if (status is "Succeeded" or "Failed" or "Cancelled" || DateTimeOffset.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private async Task<JsonElement> SendAsync(string method, object parameters)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Interlocked.Increment(ref _nextId),
            method,
            @params = parameters,
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        return document.RootElement.Clone();
    }
}
