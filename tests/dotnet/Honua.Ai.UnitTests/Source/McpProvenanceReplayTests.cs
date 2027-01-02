// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed partial class McpProvenanceReplayTests
{
    private const string ServiceId = "svc-parcels";
    private const int StorageLayerId = 42;
    private static readonly McpProvenanceCandidate FixedCandidate = new()
    {
        SourceSha = "1234567890abcdef1234567890abcdef12345678",
        ImageDigest = "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
        CandidateCutAt = DateTimeOffset.Parse("2026-12-26T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
    };

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_EmitsValidatedProvenanceAndReproducesDigestOnReplay()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        var reader = BuildStubReader();
        using var services = BuildServices(new TestHostOptions { Reader = reader, Store = store });
        var surface = BuildSurface(store);

        var alice = new CallerIdentity("tenant-a", "alice");
        var firstContext = AuthenticatedContext(services, alice);
        firstContext.Request.Headers.Authorization = "Bearer super-secret-token";
        firstContext.Request.QueryString = new QueryString("?token=leaked-query-secret");
        var queryArgs = """{"serviceId":"svc-parcels","serviceLayerIndex":0,"limit":10,"returnGeometry":false}""";
        var first = await surface.DispatchAsync(firstContext, ToolCall("q-1", QueryFeaturesTool.ToolName, queryArgs), CancellationToken.None);
        var second = await surface.DispatchAsync(AuthenticatedContext(services, alice), ToolCall("q-2", QueryFeaturesTool.ToolName, queryArgs), CancellationToken.None);

        var firstEnv = ReadAndValidateEnvelope(first!);
        var secondEnv = ReadAndValidateEnvelope(second!);
        firstEnv.Candidate.ImageDigest.Should().Be(FixedCandidate.ImageDigest);
        firstEnv.ResultDigest.Should().Be(secondEnv.ResultDigest);
        firstEnv.ExecutedRequests[0].ResponseSha256.Should().Be(secondEnv.ExecutedRequests[0].ResponseSha256);
        firstEnv.ExecutedRequests[0].Path.Should().EndWith("/FeatureServer/0/query");
        firstEnv.ExecutedRequests[0].QueryCanonical.Should().NotContain("secret").And.NotContain("token=");
        firstEnv.ReceiptId.Should().NotBe(secondEnv.ReceiptId);

        await AssertReceiptMatchesEnvelopeAsync(surface, AuthenticatedContext(services, alice), firstEnv);
    }

    private static async Task AssertReceiptMatchesEnvelopeAsync(
        McpDataAccessSurface surface,
        DefaultHttpContext callerContext,
        McpAnswerProvenanceEnvelope envelope)
    {
        var receiptRead = await surface.DispatchAsync(
            callerContext,
            ReadResource("rcpt-owner", McpResourceUris.ProvenanceReceiptUri(envelope.ReceiptId)),
            CancellationToken.None);
        receiptRead!.Error.Should().BeNull();
        using var receiptDoc = JsonDocument.Parse(receiptRead.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!);
        receiptDoc.RootElement.GetProperty("receiptId").GetString().Should().Be(envelope.ReceiptId);
        receiptDoc.RootElement.GetProperty("resultDigest").GetString().Should().Be(envelope.ResultDigest);
        receiptDoc.RootElement.GetProperty("rlsPolicyFingerprint").GetString().Should().StartWith("sha256:");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://receipts/{receiptId}")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ProvenanceReceiptResource_EnforcesSameTenantAndActorOrAdminIsolation()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = BuildSurface(store);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("q-iso", DescribeLayerTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"includeRowCount":false}"""),
            CancellationToken.None);
        var uri = McpResourceUris.ProvenanceReceiptUri(ReadAndValidateEnvelope(response!).ReceiptId);

        var otherUserSameTenant = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "bob")),
            ReadResource("rcpt-peer", uri),
            CancellationToken.None);
        otherUserSameTenant!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);

        var otherTenant = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-b", "alice")),
            ReadResource("rcpt-other-tenant", uri),
            CancellationToken.None);
        otherTenant!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);

        var adminSameTenant = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "platform-admin", "admin")),
            ReadResource("rcpt-admin", uri),
            CancellationToken.None);
        adminSameTenant!.Error.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://receipts/{receiptId}")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ProvenanceReceiptResource_ReadsReceiptWrittenByAnotherSurfaceInstanceSharingStore()
    {
        var sharedStore = new InMemoryMcpProvenanceReceiptStore();
        using var nodeAServices = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = sharedStore });
        using var nodeBServices = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = sharedStore });
        var surfaceA = BuildSurface(sharedStore);
        var surfaceB = BuildSurface(sharedStore);

        var alice = new CallerIdentity("tenant-a", "alice");
        var response = await surfaceA.DispatchAsync(
            AuthenticatedContext(nodeAServices, alice),
            ToolCall("q-node-a", QueryFeaturesTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"limit":5,"returnGeometry":false}"""),
            CancellationToken.None);
        var envelope = ReadAndValidateEnvelope(response!);

        await AssertReceiptMatchesEnvelopeAsync(surfaceB, AuthenticatedContext(nodeBServices, alice), envelope);

        var denied = await surfaceB.DispatchAsync(
            AuthenticatedContext(nodeBServices, new CallerIdentity("tenant-a", "bob")),
            ReadResource("rcpt-node-b-peer", McpResourceUris.ProvenanceReceiptUri(envelope.ReceiptId)),
            CancellationToken.None);
        denied!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_job_results")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task GetJobResults_AttachesGeoprocessingArtifactDigestsAlongsideLegacyProvenance()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = new McpDataAccessSurface(
            [new GetJobResultsTool(BuildStubJobService(), NullLogger<GetJobResultsTool>.Instance)],
            [new ProvenanceReceiptResource(store, NullLogger<ProvenanceReceiptResource>.Instance)],
            NullLogger<McpDataAccessSurface>.Instance);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("gp-1", GetJobResultsTool.ToolName, """{"jobId":"gp-42"}"""),
            CancellationToken.None);

        response!.Result!.Value.GetProperty("structuredContent").TryGetProperty("provenance", out _)
            .Should().BeTrue("legacy provenance stays intact");
        var env = ReadAndValidateEnvelope(response);
        env.Geoprocessing!.JobId.Should().Be("gp-42");
        env.Geoprocessing.Status.Should().Be("succeeded");
        env.Geoprocessing.Artifacts.Should().ContainSingle(a => a.ArtifactId == "buffer.geojson" && a.Sha256!.StartsWith("sha256:"));
        env.LegacyProvenanceUri.Should().Be("honua://results/pkg_42/provenance");
    }

    private static IGeoprocessingJobService BuildStubJobService()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobResultsAsync("gp-42", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new AnalysisResultPackage
            {
                ResultPackageId = "pkg_42",
                Status = GeoprocessingWorkflowStatus.Completed,
                Summary = new ResultSummary { Title = "Buffer output" },
                Artifacts = [new ArtifactRef { ArtifactId = "buffer.geojson", Kind = ArtifactKind.FeatureLayer, Label = "Buffered parcels", Uri = "data:application/geo+json;base64,e30=", ContentType = "application/geo+json" }],
                WorkspaceRefs = [],
                Assumptions = [],
                Errors = [],
                Provenance = new ProvenanceRecord { Sources = [new ProvenanceSource { SourceId = "parcels", Version = "2026.05" }], ProcessDefinitions = ["buffer"] },
            });
        jobService.GetJobResultsAsync("gp-failed", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new AnalysisResultPackage
            {
                ResultPackageId = "pkg_failed",
                Status = GeoprocessingWorkflowStatus.Failed,
                Summary = new ResultSummary { Title = "Buffer failed" },
                Artifacts = [],
                WorkspaceRefs = [],
                Assumptions = [],
                Errors = [],
                Provenance = new ProvenanceRecord { Sources = [new ProvenanceSource { SourceId = "parcels", Version = "2026.05" }], ProcessDefinitions = ["buffer"] },
            });
        return jobService;
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_EmitsProvenanceWithImageResponseDigest()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = pngBytes, ContentType = "image/png", Width = 256, Height = 256 });
        var tempFiles = Substitute.For<ITemporaryFileService>();
        tempFiles.StoreTemporaryFileAsync(
                Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<TimeSpan?>(),
                Arg.Any<ClaimsPrincipal?>(), Arg.Any<CancellationToken>())
            .Returns("honua://artifacts/map.png");

        using var services = BuildServices(new TestHostOptions
        {
            Reader = BuildStubReader(),
            Store = store,
            Renderer = renderer,
            TempFiles = tempFiles,
        });
        var surface = BuildSurface(store);
        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("rm-1", RenderMapTool.ToolName, """{"layers":[{"serviceId":"svc-parcels","serviceLayerIndex":0}],"bbox":[-157,20,-156,21],"width":256,"height":256}"""),
            CancellationToken.None);

        var env = ReadAndValidateEnvelope(response!);
        env.ExecutedRequests[0].Path.Should().EndWith("/MapServer/export");
        env.ExecutedRequests[0].QueryCanonical.Should().Contain("f=image");
        env.ExecutedRequests[0].ResponseSha256.Should().Be(McpCanonicalDigest.ComputeBytes(pngBytes));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_EmitsReplayableMetadataAndCountRequestsWithoutInvalidQueryParams()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = BuildSurface(store);
        var alice = new CallerIdentity("tenant-a", "alice");

        var withCount = await surface.DispatchAsync(
            AuthenticatedContext(services, alice),
            ToolCall("dl-1", DescribeLayerTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"includeRowCount":true}"""),
            CancellationToken.None);
        var replay = await surface.DispatchAsync(
            AuthenticatedContext(services, alice),
            ToolCall("dl-2", DescribeLayerTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"includeRowCount":true}"""),
            CancellationToken.None);
        var schemaOnly = await surface.DispatchAsync(
            AuthenticatedContext(services, alice),
            ToolCall("dl-3", DescribeLayerTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"includeRowCount":false}"""),
            CancellationToken.None);

        var env = ReadAndValidateEnvelope(withCount!);
        env.ResultDigest.Should().Be(ReadAndValidateEnvelope(replay!).ResultDigest);
        env.ExecutedRequests.Should().HaveCount(2);
        env.ExecutedRequests[0].Path.Should().EndWith("/FeatureServer/0");
        env.ExecutedRequests[0].QueryCanonical.Should().Be("f=json");
        env.ExecutedRequests[1].Path.Should().EndWith("/FeatureServer/0/query");
        env.ExecutedRequests[1].QueryCanonical.Should().Contain("f=json").And.Contain("returnCountOnly=true");

        var schemaOnlyEnv = ReadAndValidateEnvelope(schemaOnly!);
        schemaOnlyEnv.ExecutedRequests.Should().ContainSingle();
        schemaOnlyEnv.ExecutedRequests[0].QueryCanonical.Should().Be("f=json");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_CountOnly_EmitsJsonFormatAndWhereFilter()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = BuildSurface(store);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("qc-1", QueryFeaturesTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"returnCountOnly":true}"""),
            CancellationToken.None);

        var env = ReadAndValidateEnvelope(response!);
        env.ExecutedRequests.Should().ContainSingle();
        env.ExecutedRequests[0].QueryCanonical.Should()
            .Contain("f=json")
            .And.NotContain("f=geojson")
            .And.Contain("returnCountOnly=true")
            .And.Contain("where=1%3D1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_get_job_results")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task GetJobResults_TerminalFailedJob_EmitsValidatedGeoprocessingFailureReceipt()
    {
        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = new McpDataAccessSurface(
            [new GetJobResultsTool(BuildStubJobService(), NullLogger<GetJobResultsTool>.Instance)],
            [new ProvenanceReceiptResource(store, NullLogger<ProvenanceReceiptResource>.Instance)],
            NullLogger<McpDataAccessSurface>.Instance);

        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("gp-fail", GetJobResultsTool.ToolName, """{"jobId":"gp-failed"}"""),
            CancellationToken.None);

        var env = ReadAndValidateEnvelope(response!);
        env.Geoprocessing!.JobId.Should().Be("gp-failed");
        env.Geoprocessing.Status.Should().Be("failed");
        env.Geoprocessing.Artifacts.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task GeospatialMcpSchemaIndex_PinsAnswerProvenanceSchemaAndValidatesLiveEnvelope()
    {
        var schemaRoot = Path.Join(AppContext.BaseDirectory, "ConformanceSchemas", "geospatial-mcp");
        var indexPath = Path.Join(schemaRoot, "index.json");
        var pinnedPath = Path.Join(schemaRoot, "common", "answer-provenance.schema.json");
        File.Exists(pinnedPath).Should().BeTrue("answer-provenance schema must be vendored under geospatial-mcp/common/");

        using var indexDoc = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath));
        var pinnedEntry = indexDoc.RootElement.GetProperty("common").EnumerateArray()
            .Single(static item => item.GetProperty("name").GetString() == "AnswerProvenance");
        pinnedEntry.GetProperty("schema").GetString().Should().Be("common/answer-provenance.schema.json");

        var store = new InMemoryMcpProvenanceReceiptStore();
        using var services = BuildServices(new TestHostOptions { Reader = BuildStubReader(), Store = store });
        var surface = BuildSurface(store);
        var response = await surface.DispatchAsync(
            AuthenticatedContext(services, new CallerIdentity("tenant-a", "alice")),
            ToolCall("schema-1", QueryFeaturesTool.ToolName, """{"serviceId":"svc-parcels","serviceLayerIndex":0,"limit":5,"returnGeometry":false}"""),
            CancellationToken.None);

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.GetRawText());
        var rawEnvelope = result
            .GetProperty("structuredContent")
            .GetProperty(McpAnswerProvenanceConstants.PropertyName)
            .GetRawText();
        var schema = JSchema.Parse(await File.ReadAllTextAsync(pinnedPath));
        JObject.Parse(rawEnvelope).IsValid(schema, out IList<string> schemaErrors).Should().BeTrue(
            string.Join("; ", schemaErrors));
    }

    private static McpAnswerProvenanceEnvelope ReadAndValidateEnvelope(McpJsonRpcResponse response)
    {
        response.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.GetRawText());
        var structured = result.GetProperty("structuredContent");
        var envElement = structured.GetProperty(McpAnswerProvenanceConstants.PropertyName);
        var envelope = envElement.Deserialize(McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
        envelope.Should().NotBeNull();

        var excluded = new HashSet<string>(StringComparer.Ordinal) { "dataTrust", McpAnswerProvenanceConstants.PropertyName };
        var expectedDigest = McpCanonicalDigest.ComputeExcluding(structured, excluded);
        envelope!.ResultDigest.Should().Be(expectedDigest);
        McpProvenanceEnvelopeValidator.Validate(envelope).Should().BeEmpty();
        return envelope;
    }

    private static McpDataAccessSurface BuildSurface(IMcpProvenanceReceiptStore store) => new(
        [
            new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance),
            new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
            new RenderMapTool(NullLogger<RenderMapTool>.Instance),
        ],
        [new ProvenanceReceiptResource(store, NullLogger<ProvenanceReceiptResource>.Instance)],
        NullLogger<McpDataAccessSurface>.Instance);

    private static IFeatureReader BuildStubReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        var feature = new Feature
        {
            Id = 1,
            Geometry = null,
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("objectid", 1).Add("name", "Lot A"),
        };
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature> { Items = [feature], HasMoreResults = false, TotalCount = 1 });
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        return reader;
    }

    private sealed record TestHostOptions
    {
        public required IFeatureReader Reader { get; init; }
        public required IMcpProvenanceReceiptStore Store { get; init; }
        public IRasterMapRenderer? Renderer { get; init; }
        public ITemporaryFileService? TempFiles { get; init; }
        public IGeometryService GeometryService { get; init; } = Substitute.For<IGeometryService>();
    }

    private readonly record struct CallerIdentity(string TenantId, string Subject, string? Role = null);

    private static MetadataV2GraphSnapshot BuildMetadataSnapshot()
    {
        static MetadataV2ObjectMetadata Meta(string id) => new() { Id = id, Name = "parcels", Tenant = "tenant-a" };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = Meta("bind-parcels"),
            ResourceId = "res-parcels",
            StorageLayerId = StorageLayerId,
            Locator = "public.parcels",
        };
        var resource = new MetadataV2Object
        {
            Metadata = Meta("res-parcels"),
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = [binding.Metadata.Id],
            PrimaryStorageBindingId = binding.Metadata.Id,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
            ],
        };
        var service = new MetadataV2Service { Metadata = Meta(ServiceId), Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer] };
        var publication = new MetadataV2Layer
        {
            Metadata = Meta("pub-parcels"),
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 0,
        };
        var graph = new MetadataV2Graph { Revision = 4, Resources = [resource], StorageBindings = [binding], Services = [service], Publications = [publication] };
        return new MetadataV2GraphSnapshot(graph, "etag-4", DateTimeOffset.UtcNow);
    }

    private static ServiceProvider BuildServices(TestHostOptions options)
    {
        var snapshot = BuildMetadataSnapshot();
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Honua.Core.Features.Security.Domain.AccessDecision.Allowed());
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Task.FromResult(Honua.Core.Features.Security.Domain.AccessDecision.Allowed()));

        var services = new ServiceCollection();
        services.AddSingleton(graphProvider);
        services.AddSingleton(options.Reader);
        services.AddSingleton(options.GeometryService);
        services.AddSingleton(Substitute.For<IFilterExpressionService>());
        services.AddSingleton(evaluator);
        services.AddSingleton(options.Store);
        services.AddSingleton<IMcpCandidateIdentityProvider>(new DefaultMcpCandidateIdentityProvider(FixedCandidate));
        if (options.Renderer is not null) services.AddSingleton(options.Renderer);
        if (options.TempFiles is not null) services.AddSingleton(options.TempFiles);
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services, CallerIdentity caller)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, caller.Subject),
            new(ClaimTypes.Name, caller.Subject),
            new("iss", "https://issuer.test"),
            new(CanonicalSecurityActor.EffectiveTenantClaim, caller.TenantId),
        };
        if (caller.Role is { Length: > 0 } role)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, authenticationType: "TestAuth");
        var tenantClaim = identity.FindFirst(CanonicalSecurityActor.EffectiveTenantClaim)!;
        tenantClaim.Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;

        var tenantContext = new RequestTenantContext();
        tenantContext.Set(caller.TenantId, TenantContextSource.Claim);
        var scopeServices = new ServiceCollection();
        scopeServices.AddSingleton<ITenantContext>(tenantContext);
        return new DefaultHttpContext
        {
            RequestServices = new CompositeServiceProvider(scopeServices.BuildServiceProvider(), services),
            User = new ClaimsPrincipal(identity),
        };
    }

    private static McpJsonRpcRequest ToolCall(string id, string toolName, string argsJson)
    {
        using var doc = JsonDocument.Parse($$"""{"jsonrpc":"2.0","id":"{{id}}","method":"tools/call","params":{"name":"{{toolName}}","arguments": {{argsJson}} } }""");
        return doc.RootElement.Deserialize(McpJsonContext.Default.McpJsonRpcRequest)!;
    }

    private static McpJsonRpcRequest ReadResource(string id, string uri)
    {
        using var doc = JsonDocument.Parse($$"""{"jsonrpc":"2.0","id":"{{id}}","method":"resources/read","params":{"uri":"{{uri}}" } }""");
        return doc.RootElement.Deserialize(McpJsonContext.Default.McpJsonRpcRequest)!;
    }

    private sealed class CompositeServiceProvider(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => primary.GetService(serviceType) ?? fallback.GetService(serviceType);
    }
}
