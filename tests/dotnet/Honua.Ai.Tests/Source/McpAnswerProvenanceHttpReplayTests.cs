// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed partial class McpAnswerProvenanceHttpReplayTests : IAsyncLifetime
{
    private const string ServiceId = "test";
    private const int LayerIndex = 0;
    private const string ReaderRole = "provenance-reader";
    private const string SucceededJobId = "gp-provenance-ok";
    private const string FailedJobId = "gp-provenance-failed";
    private static readonly McpProvenanceCandidate FixedCandidate = new()
    {
        SourceSha = "1234567890abcdef1234567890abcdef12345678",
        ImageDigest = "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
        CandidateCutAt = DateTimeOffset.Parse("2026-12-26T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
    };

    private readonly WebAppFixture _fixture = CreateHostFixture();

    private static WebAppFixture CreateHostFixture() => new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            builder.UseSetting("MultiTenancy:Enabled", "true");
        })
        .ConfigureServices(ConfigureTestServices);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(LayerIndex, accessPolicy: new AccessPolicy
        {
            AllowAnonymous = false,
            AllowAnonymousWrite = false,
            AllowedRoles = [ReaderRole],
        });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_OverHttp_EmitsProvenanceResolvesReceiptAndReplaysRecordedRequests()
    {
        using var alice = CreateClient(new TestCaller("alice", "public", ReaderRole));
        using var bob = CreateClient(new TestCaller("bob", "public", ReaderRole));
        using var otherTenant = CreateClient(new TestCaller("alice", "tenant-b", ReaderRole));
        using var tenantAdmin = CreateClient(new TestCaller("admin-a", "public", $"{ReaderRole},admin"));

        const string featureArgs = """{"serviceId":"test","serviceLayerIndex":0,"bbox":[-123,37,-121.5,38.4],"limit":10,"returnGeometry":false}""";
        var first = await CallMcpToolAsync(alice, QueryFeaturesTool.ToolName, featureArgs);
        var replay = await CallMcpToolAsync(alice, QueryFeaturesTool.ToolName, featureArgs);

        var env = ValidateEnvelopeAgainstSchema(first);
        var replayEnv = ValidateEnvelopeAgainstSchema(replay);
        env.Candidate.ImageDigest.Should().Be(FixedCandidate.ImageDigest);
        env.ResultDigest.Should().Be(replayEnv.ResultDigest);
        env.ExecutedRequests[0].ResponseSha256.Should().Be(replayEnv.ExecutedRequests[0].ResponseSha256);

        await AssertReplayJsonRequestSucceedsAsync(alice, env.ExecutedRequests[0], "features");
        await AssertReceiptAccessControlAsync(
            new ReceiptAccessClients
            {
                Owner = alice,
                SameTenantPeer = bob,
                CrossTenantCaller = otherTenant,
                SameTenantAdmin = tenantAdmin,
            },
            env);

        const string countArgs = """{"serviceId":"test","serviceLayerIndex":0,"returnCountOnly":true}""";
        var countResult = await CallMcpToolAsync(alice, QueryFeaturesTool.ToolName, countArgs);
        var countEnv = ValidateEnvelopeAgainstSchema(countResult);
        countEnv.ExecutedRequests[0].QueryCanonical.Should().Contain("f=json").And.Contain("returnCountOnly=true");
        using var replayedCount = await AssertReplayJsonRequestSucceedsAsync(alice, countEnv.ExecutedRequests[0], "count");
        replayedCount.RootElement.GetProperty("count").GetInt64().Should().Be(5);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_OverHttp_EmitsProvenanceAndReplaysMetadataAndCountRequests()
    {
        using var alice = CreateClient(new TestCaller("alice", "public", ReaderRole));

        const string withCountArgs = """{"serviceId":"test","serviceLayerIndex":0,"includeRowCount":true}""";
        var first = await CallMcpToolAsync(alice, DescribeLayerTool.ToolName, withCountArgs);
        var replay = await CallMcpToolAsync(alice, DescribeLayerTool.ToolName, withCountArgs);

        var env = ValidateEnvelopeAgainstSchema(first);
        var replayEnv = ValidateEnvelopeAgainstSchema(replay);
        env.ResultDigest.Should().Be(replayEnv.ResultDigest);
        env.ExecutedRequests.Should().HaveCount(2);
        env.ExecutedRequests[0].QueryCanonical.Should().Be("f=json");

        using var metadataDoc = await AssertReplayJsonRequestSucceedsAsync(alice, env.ExecutedRequests[0], "fields");
        metadataDoc.RootElement.GetProperty("id").GetInt32().Should().Be(LayerIndex);
        using var countDoc = await AssertReplayJsonRequestSucceedsAsync(alice, env.ExecutedRequests[1], "count");
        countDoc.RootElement.GetProperty("count").GetInt64().Should().Be(5);

        var schemaOnly = await CallMcpToolAsync(
            alice,
            DescribeLayerTool.ToolName,
            """{"serviceId":"test","serviceLayerIndex":0,"includeRowCount":false}""");
        var schemaOnlyEnv = ValidateEnvelopeAgainstSchema(schemaOnly);
        schemaOnlyEnv.ExecutedRequests.Should().ContainSingle();
        await AssertReplayJsonRequestSucceedsAsync(alice, schemaOnlyEnv.ExecutedRequests[0], "fields");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_OverHttp_EmitsProvenanceAndReplaysExportPng()
    {
        using var alice = CreateClient(new TestCaller("alice", "public", ReaderRole));
        const string renderArgs = """{"layers":[{"serviceId":"test","serviceLayerIndex":0}],"bbox":[-123,37,-121.5,38.4],"width":64,"height":64,"maxInlineBytes":262144}""";

        var first = await CallMcpToolAsync(alice, RenderMapTool.ToolName, renderArgs);
        var replay = await CallMcpToolAsync(alice, RenderMapTool.ToolName, renderArgs);

        var env = ValidateEnvelopeAgainstSchema(first);
        var replayEnv = ValidateEnvelopeAgainstSchema(replay);
        env.ResultDigest.Should().Be(replayEnv.ResultDigest);
        env.ExecutedRequests[0].Path.Should().EndWith("/MapServer/export");
        env.ExecutedRequests[0].QueryCanonical.Should().Contain("f=image");
        env.ExecutedRequests[0].ResponseSha256.Should().Be(replayEnv.ExecutedRequests[0].ResponseSha256);

        var replayUrl = BuildReplayUri(env.ExecutedRequests[0]);
        using var pngResponse = await alice.GetAsync(replayUrl);
        pngResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        pngResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var bytes = await pngResponse.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().BeGreaterThan(8);
        bytes[..4].Should().Equal(0x89, 0x50, 0x4E, 0x47);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_job_results")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task GetJobResults_OverHttp_EmitsArtifactDigestsAndReplaysOgcResultsEndpoint()
    {
        using var alice = CreateClient(new TestCaller("alice", "public", ReaderRole));
        const string okArgs = $$"""{"jobId":"{{SucceededJobId}}"}""";

        var first = await CallMcpToolAsync(alice, GetJobResultsTool.ToolName, okArgs);
        var replay = await CallMcpToolAsync(alice, GetJobResultsTool.ToolName, okArgs);

        var env = ValidateEnvelopeAgainstSchema(first);
        var replayEnv = ValidateEnvelopeAgainstSchema(replay);
        env.ResultDigest.Should().Be(replayEnv.ResultDigest);
        env.Geoprocessing!.JobId.Should().Be(SucceededJobId);
        env.Geoprocessing.Status.Should().Be("succeeded");
        env.Geoprocessing.Artifacts.Should().ContainSingle(
            static a => a.ArtifactId == "buffer.geojson" && a.Sha256!.StartsWith("sha256:", StringComparison.Ordinal));
        env.LegacyProvenanceUri.Should().Be("honua://results/pkg_http_ok/provenance");

        using var ogcReplay = await alice.GetAsync(BuildReplayUri(env.ExecutedRequests[0]));
        ogcReplay.StatusCode.Should().Be(HttpStatusCode.OK, await ogcReplay.Content.ReadAsStringAsync());

        var failed = await CallMcpToolAsync(alice, GetJobResultsTool.ToolName, $$"""{"jobId":"{{FailedJobId}}"}""");
        var failedEnv = ValidateEnvelopeAgainstSchema(failed);
        failedEnv.Geoprocessing!.JobId.Should().Be(FailedJobId);
        failedEnv.Geoprocessing.Status.Should().Be("failed");
        failedEnv.Geoprocessing.Artifacts.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [Endpoint("POST /mcp resources/read honua://receipts/{receiptId}")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ProvenanceReceipt_IssuedByOneHost_IsReadableFromSecondHostSharingPostgres()
    {
        using var aliceOnHostA = CreateClient(new TestCaller("alice", "public", ReaderRole));
        const string featureArgs = """{"serviceId":"test","serviceLayerIndex":0,"limit":5,"returnGeometry":false}""";
        var response = await CallMcpToolAsync(aliceOnHostA, QueryFeaturesTool.ToolName, featureArgs);
        var envelope = ValidateEnvelopeAgainstSchema(response);

        var hostB = CreateHostFixture()
            .UseDatabaseOf(_fixture.Postgres)
            .ShareSchemaWith(_fixture);
        try
        {
            await hostB.InitializeAsync();
            using var aliceOnHostB = CreateClient(hostB, new TestCaller("alice", "public", ReaderRole));
            using var bobOnHostB = CreateClient(hostB, new TestCaller("bob", "public", ReaderRole));
            using var otherTenantOnHostB = CreateClient(hostB, new TestCaller("alice", "tenant-b", ReaderRole));
            using var adminOnHostB = CreateClient(hostB, new TestCaller("admin-a", "public", $"{ReaderRole},admin"));

            await AssertReceiptAccessControlAsync(
                new ReceiptAccessClients
                {
                    Owner = aliceOnHostB,
                    SameTenantPeer = bobOnHostB,
                    CrossTenantCaller = otherTenantOnHostB,
                    SameTenantAdmin = adminOnHostB,
                },
                envelope);
        }
        finally
        {
            await hostB.DisposeAsync();
        }
    }
}
