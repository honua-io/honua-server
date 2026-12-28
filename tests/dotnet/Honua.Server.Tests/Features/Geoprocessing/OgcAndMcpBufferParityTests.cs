// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Tests.Features.OperationsToolset;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Mcp)]
public sealed class OgcAndMcpBufferParityTests
{
    private const string PointZeroWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const double BufferDistanceMeters = 500.0;
    private const double ExpectedMetricArea = Math.PI * BufferDistanceMeters * BufferDistanceMeters;

    private const string ValidBufferPlanJson = $$$"""
        {"planId":"parity-buffer-500m","steps":[{"stepId":"buffer-point","kind":"Geoprocess","processId":"geometry.buffer","inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":"32610","distance":"500","geodesic":"false"},"dependsOn":[]}],"outputs":["FeatureLayer"]}
        """;

    private const string InvalidDistanceBufferPlanJson = $$$"""
        {"planId":"parity-buffer-invalid","steps":[{"stepId":"buffer-point","kind":"Geoprocess","processId":"geometry.buffer","inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":"32610","distance":"-50","geodesic":"false"},"dependsOn":[]}],"outputs":["FeatureLayer"]}
        """;

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("GET /ogc/processes/processes/{processId}")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    [Endpoint("POST /mcp")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task GeometryBuffer_OgcAndMcpPlanTools_MatchResultApprovalAndErrorBehavior()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var admin = host.Fixture.CreateAdminClient();
        using var proposer = await HumanApprovedOperation.CreateProposerClientAsync(host.Fixture);
        var mcp = new McpJsonRpcClient(proposer);

        await AssertDiscoveryParityAsync(proposer, mcp);

        var ogcGeometry = await RunOgcBufferAndReadGeometryAsync(admin);
        await AssertOgcApprovalGateForProposerAsync(host, proposer);
        var mcpGeometry = await RunMcpApprovedBufferAndReadGeometryAsync(host, mcp);
        AssertBufferGeometryParity(ogcGeometry, mcpGeometry);

        await AssertInvalidInputErrorParityAsync(host, admin, mcp);
        await AssertAnonymousDenialParityAsync(host.Fixture);
    }

    private static async Task AssertOgcApprovalGateForProposerAsync(AgentJourneyHost host, HttpClient proposer)
    {
        var jobsBefore = await host.CountJobsAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/processes/processes/geometry.buffer/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(
            $$$"""{"response":"raw","inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":32610,"distance":500,"geodesic":false}}""",
            Encoding.UTF8, "application/json");
        using var gated = await proposer.SendAsync(request);
        var gatedBody = await gated.Content.ReadAsStringAsync();
        gated.StatusCode.Should().Be(HttpStatusCode.Forbidden, gatedBody);
        gatedBody.Should().Contain("Approval required").And.Contain("proposalId");
        (await host.CountJobsAsync()).Should().Be(jobsBefore, "OGC approval-gated submission must not start a job before approval");
    }

    private static async Task AssertDiscoveryParityAsync(HttpClient client, McpJsonRpcClient mcp)
    {
        using var ogcResp = await client.GetAsync("/ogc/processes/processes/geometry.buffer");
        var ogcBody = await ogcResp.Content.ReadAsStringAsync();
        ogcResp.StatusCode.Should().Be(HttpStatusCode.OK, ogcBody);
        using var ogcDoc = JsonDocument.Parse(ogcBody);
        ogcDoc.RootElement.GetProperty("id").GetString().Should().Be("geometry.buffer");
        var ogcInputs = ogcDoc.RootElement.GetProperty("inputs");
        ogcInputs.TryGetProperty("wkb", out _).Should().BeTrue();
        ogcInputs.TryGetProperty("srid", out _).Should().BeTrue();
        ogcInputs.TryGetProperty("distance", out _).Should().BeTrue();

        var mcpCatalog = await mcp.ReadResourceAsync("honua://catalog/processes");
        var processes = mcpCatalog.GetProperty("processes").EnumerateArray();
        var mcpBuffer = processes.Should().ContainSingle(p => p.GetProperty("processId").GetString() == "geometry.buffer").Subject;
        var mcpParamNames = mcpBuffer.GetProperty("parameters").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()).ToArray();
        mcpParamNames.Should().Contain(["wkb", "srid", "distance"]);
    }

    private static async Task<JsonElement> RunOgcBufferAndReadGeometryAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/processes/processes/geometry.buffer/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(
            $$$"""{"response":"raw","inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":32610,"distance":500,"geodesic":false}}""",
            Encoding.UTF8, "application/json");
        using var submit = await client.SendAsync(request);
        var submitBody = await submit.Content.ReadAsStringAsync();
        submit.StatusCode.Should().Be(HttpStatusCode.Created, submitBody);
        using var statusDoc = JsonDocument.Parse(submitBody);
        var ogcJobId = statusDoc.RootElement.GetProperty("jobID").GetString()!;

        (await WaitForOgcJobAsync(client, ogcJobId)).Should().Be("successful");

        using var resultsResp = await client.GetAsync($"/ogc/processes/jobs/{ogcJobId}/results");
        var resultsBody = await resultsResp.Content.ReadAsStringAsync();
        resultsResp.StatusCode.Should().Be(HttpStatusCode.OK, resultsBody);
        using var geoDoc = JsonDocument.Parse(resultsBody);
        return ExtractPolygonGeometry(geoDoc.RootElement);
    }

    private static async Task<string> WaitForOgcJobAsync(HttpClient client, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            using var resp = await client.GetAsync($"/ogc/processes/jobs/{jobId}");
            var body = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var doc = JsonDocument.Parse(body);
            var status = doc.RootElement.GetProperty("status").GetString()!;
            if (status is "successful" or "failed" or "dismissed" || DateTimeOffset.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private static async Task<JsonElement> RunMcpApprovedBufferAndReadGeometryAsync(
        AgentJourneyHost host,
        McpJsonRpcClient mcp)
    {
        var validated = await mcp.CallToolAsync("honua_validate_plan", JsonElement.Parse(
            $$"""{"plan":{{ValidBufferPlanJson}}}"""));
        validated.GetProperty("isExecutable").GetBoolean().Should().BeTrue(validated.GetRawText());

        var jobsBeforeProposal = await host.CountJobsAsync();
        var proposed = await mcp.CallToolAsync("honua_execute_plan", JsonElement.Parse(
            $$"""{"plan":{{ValidBufferPlanJson}},"idempotencyKey":"parity-mcp-buffer-{{Guid.NewGuid():N}}"}"""));
        AgentJourneyAssertions.ShouldBeProposal(proposed);
        var proposalId = proposed.GetProperty("proposalId").GetString()!;
        (await host.CountJobsAsync()).Should().Be(jobsBeforeProposal, "MCP plan execution requires human approval before starting");

        await host.ApproveAsync(proposalId);
        var mcpJobId = await mcp.ReadApprovedJobIdAsync(proposalId);
        (await mcp.WaitForJobAsync(mcpJobId)).Should().Be("Succeeded");

        var results = await mcp.CallToolAsync("honua_get_job_results", JsonElement.Parse(
            $$"""{"jobId":"{{mcpJobId}}","includeUri":true}"""));
        var artifact = results.GetProperty("artifacts").EnumerateArray().Should().ContainSingle().Subject;
        var dataUri = artifact.GetProperty("uri").GetString()!;
        using var artifactDoc = DecodeDataUriJson(dataUri);
        return ExtractPolygonGeometry(artifactDoc.RootElement);
    }

    private static void AssertBufferGeometryParity(JsonElement ogcGeometry, JsonElement mcpGeometry)
    {
        ogcGeometry.GetProperty("type").GetString().Should().Be("Polygon");
        mcpGeometry.GetProperty("type").GetString().Should().Be("Polygon");

        var ogcRing = ReadOuterRing(ogcGeometry);
        var mcpRing = ReadOuterRing(mcpGeometry);
        ogcRing.Should().HaveSameCount(mcpRing);

        var (ogcMinX, ogcMinY, ogcMaxX, ogcMaxY) = ComputeBounds(ogcRing);
        var (mcpMinX, mcpMinY, mcpMaxX, mcpMaxY) = ComputeBounds(mcpRing);
        ogcMinX.Should().BeApproximately(-BufferDistanceMeters, 1.0);
        ogcMaxX.Should().BeApproximately(BufferDistanceMeters, 1.0);
        ogcMinY.Should().BeApproximately(-BufferDistanceMeters, 1.0);
        ogcMaxY.Should().BeApproximately(BufferDistanceMeters, 1.0);

        mcpMinX.Should().BeApproximately(ogcMinX, 1e-6);
        mcpMinY.Should().BeApproximately(ogcMinY, 1e-6);
        mcpMaxX.Should().BeApproximately(ogcMaxX, 1e-6);
        mcpMaxY.Should().BeApproximately(ogcMaxY, 1e-6);

        var ogcArea = ComputeRingArea(ogcRing);
        var mcpArea = ComputeRingArea(mcpRing);
        ogcArea.Should().BeApproximately(ExpectedMetricArea, ExpectedMetricArea * 0.02);
        mcpArea.Should().BeApproximately(ogcArea, 1e-3);
    }

    private static async Task AssertInvalidInputErrorParityAsync(
        AgentJourneyHost host,
        HttpClient proposer,
        McpJsonRpcClient mcp)
    {
        var jobsBefore = await host.CountJobsAsync();
        var proposalsBefore = await host.CountProposalsAsync();

        using var ogcBadContent = new StringContent(
            $$$"""{"inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":32610,"distance":-50,"geodesic":false}}""",
            Encoding.UTF8, "application/json");
        using var ogcBad = await proposer.PostAsync("/ogc/processes/processes/geometry.buffer/execution", ogcBadContent);
        ogcBad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ogcBad.Content.ReadAsStringAsync()).Should().Contain("distance");

        var mcpValidated = await mcp.CallToolAsync("honua_validate_plan", JsonElement.Parse(
            $$"""{"plan":{{InvalidDistanceBufferPlanJson}}}"""));
        mcpValidated.GetProperty("isExecutable").GetBoolean().Should().BeFalse(mcpValidated.GetRawText());

        var mcpExecute = () => mcp.CallToolAsync("honua_execute_plan", JsonElement.Parse(
            $$"""{"plan":{{InvalidDistanceBufferPlanJson}},"idempotencyKey":"parity-invalid-{{Guid.NewGuid():N}}"}"""));
        await mcpExecute.Should().ThrowAsync<Xunit.Sdk.XunitException>();

        (await host.CountJobsAsync()).Should().Be(jobsBefore, "invalid buffer inputs must not start a job");
        (await host.CountProposalsAsync()).Should().Be(proposalsBefore, "invalid buffer inputs must not file a proposal");
    }

    private static async Task AssertAnonymousDenialParityAsync(WebAppFixture fixture)
    {
        using var anonymous = fixture.CreateClient();
        using var ogcContent = new StringContent(
            $$$"""{"inputs":{"wkb":"{{{PointZeroWkbBase64}}}","srid":32610,"distance":500,"geodesic":false}}""",
            Encoding.UTF8, "application/json");
        using var ogcAnon = await anonymous.PostAsync("/ogc/processes/processes/geometry.buffer/execution", ogcContent);
        ogcAnon.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var mcpContent = new StringContent(
            $$$$"""{"jsonrpc":"2.0","id":"anon-1","method":"tools/call","params":{"name":"honua_execute_plan","arguments":{"plan":{{{{ValidBufferPlanJson}}}}}}}""",
            Encoding.UTF8, "application/json");
        using var mcpAnon = await anonymous.PostAsync("/mcp", mcpContent);
        var mcpBody = await mcpAnon.Content.ReadAsStringAsync();
        if (mcpAnon.StatusCode == HttpStatusCode.OK)
        {
            using var doc = JsonDocument.Parse(mcpBody);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                error.GetProperty("data").GetProperty("code").GetString().Should().Be("UNAUTHENTICATED");
            }
            else
            {
                var result = doc.RootElement.GetProperty("result");
                result.GetProperty("isError").GetBoolean().Should().BeTrue(mcpBody);
                var structured = result.GetProperty("structuredContent");
                structured.GetProperty("code").GetString().Should().Be("unauthenticated");
                structured.GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue(mcpBody);
            }
        }
        else
        {
            mcpAnon.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private static JsonDocument DecodeDataUriJson(string dataUri)
    {
        dataUri.Should().StartWith("data:");
        var commaIndex = dataUri.IndexOf(',');
        commaIndex.Should().BeGreaterThan(0);
        var metadata = dataUri[..commaIndex];
        var payload = dataUri[(commaIndex + 1)..];
        var json = metadata.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(payload))
            : Uri.UnescapeDataString(payload);
        return JsonDocument.Parse(json);
    }

    private static JsonElement ExtractPolygonGeometry(JsonElement root)
    {
        if (root.TryGetProperty("type", out var typeProp))
        {
            var type = typeProp.GetString();
            if (type == "FeatureCollection")
            {
                return root.GetProperty("features")[0].GetProperty("geometry").Clone();
            }

            if (type == "Feature")
            {
                return root.GetProperty("geometry").Clone();
            }

            if (type == "Polygon")
            {
                return root.Clone();
            }
        }

        throw new InvalidOperationException($"Unexpected GeoJSON payload: {root.GetRawText()}");
    }

    private static (double X, double Y)[] ReadOuterRing(JsonElement polygon)
        => polygon.GetProperty("coordinates")[0].EnumerateArray()
            .Select(pt => (pt[0].GetDouble(), pt[1].GetDouble()))
            .ToArray();

    private static (double MinX, double MinY, double MaxX, double MaxY) ComputeBounds((double X, double Y)[] ring)
        => (ring.Min(p => p.X), ring.Min(p => p.Y), ring.Max(p => p.X), ring.Max(p => p.Y));

    private static double ComputeRingArea((double X, double Y)[] ring)
    {
        double sum = 0;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            sum += (ring[i].X * ring[i + 1].Y) - (ring[i + 1].X * ring[i].Y);
        }

        return Math.Abs(sum) * 0.5;
    }
}
