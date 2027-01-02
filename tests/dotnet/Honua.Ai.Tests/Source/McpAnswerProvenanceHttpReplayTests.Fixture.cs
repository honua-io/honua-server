// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Geoprocessing;
using Honua.Infrastructure.Security;
using Honua.TestKit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpAnswerProvenanceHttpReplayTests
{
    private static void ConfigureTestServices(IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ProvenanceAuthHandler>(ProvenanceAuthHandler.SchemeName, _ => { });
        services.PostConfigureAll<AuthenticationOptions>(options =>
        {
            options.DefaultAuthenticateScheme = ProvenanceAuthHandler.SchemeName;
            options.DefaultChallengeScheme = ProvenanceAuthHandler.SchemeName;
            options.DefaultScheme = ProvenanceAuthHandler.SchemeName;
        });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, QueryFeaturesTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, DescribeLayerTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RenderMapTool>());
        services.RemoveAll<IMcpCandidateIdentityProvider>();
        services.AddSingleton<IMcpCandidateIdentityProvider>(new DefaultMcpCandidateIdentityProvider(FixedCandidate));
        services.RemoveAll<IOperatorAuthorizationEvaluator>();
        services.AddSingleton<IOperatorAuthorizationEvaluator, AdmitEveryOperatorRequest>();
        services.RemoveAll<IGeoprocessingJobService>();
        services.AddSingleton(BuildStubJobService());
    }

    private static IGeoprocessingJobService BuildStubJobService()
    {
        var now = DateTimeOffset.UtcNow;
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var artifact = new ArtifactRef
        {
            ArtifactId = "buffer.geojson",
            Kind = ArtifactKind.FeatureLayer,
            Label = "Buffered features",
            Uri = "data:application/geo+json;base64,eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24iLCJmZWF0dXJlcyI6W119",
            ContentType = "application/geo+json",
        };
        var okPackage = CreateResultPackage("pkg_http_ok", GeoprocessingWorkflowStatus.Completed, [artifact]);
        var failedPackage = CreateResultPackage("pkg_http_failed", GeoprocessingWorkflowStatus.Failed, []);

        jobService.GetJobResultsAsync(SucceededJobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(okPackage);
        jobService.GetJobAsync(SucceededJobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateJobRecord(SucceededJobId, ExecutionJobStatus.Succeeded, now));
        jobService.GetJobResultsAsync(FailedJobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(failedPackage);
        jobService.GetJobAsync(FailedJobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateJobRecord(FailedJobId, ExecutionJobStatus.Failed, now));
        return jobService;
    }

    private static AnalysisResultPackage CreateResultPackage(
        string packageId,
        GeoprocessingWorkflowStatus status,
        IReadOnlyList<ArtifactRef> artifacts)
    {
        return new AnalysisResultPackage
        {
            ResultPackageId = packageId,
            Status = status,
            Summary = new ResultSummary { Title = "Buffer aggregate" },
            Artifacts = artifacts,
            WorkspaceRefs = [],
            Assumptions = [],
            Errors = [],
            Provenance = new ProvenanceRecord
            {
                Sources = [new ProvenanceSource { SourceId = "test/0", Version = "rev:1" }],
                ProcessDefinitions = ["analytics.buffer-aggregate"],
            },
        };
    }

    private static ExecutionJobRecord CreateJobRecord(string jobId, ExecutionJobStatus status, DateTimeOffset timestamp) => new()
    {
        OperationId = jobId,
        Status = status,
        CreatedAt = timestamp,
        UpdatedAt = timestamp,
        CompletedAt = timestamp,
        ErrorMessage = status == ExecutionJobStatus.Failed ? "synthetic terminal failure" : null,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "in-memory",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "analytics.buffer-aggregate",
        },
    };

    private static McpAnswerProvenanceEnvelope ValidateEnvelopeAgainstSchema(JsonElement toolResult)
    {
        toolResult.GetProperty("isError").GetBoolean().Should().BeFalse(toolResult.GetRawText());
        var structured = toolResult.GetProperty("structuredContent");
        var envElement = structured.GetProperty(McpAnswerProvenanceConstants.PropertyName);
        var envelope = envElement.Deserialize(McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
        envelope.Should().NotBeNull();

        var excluded = new HashSet<string>(StringComparer.Ordinal) { "dataTrust", "dataTrustNotice", McpAnswerProvenanceConstants.PropertyName };
        envelope!.ResultDigest.Should().Be(McpCanonicalDigest.ComputeExcluding(structured, excluded));
        McpProvenanceEnvelopeValidator.Validate(envelope).Should().BeEmpty();

        var schemaPath = Path.Join(
            AppContext.BaseDirectory,
            "ConformanceSchemas",
            "geospatial-mcp",
            "common",
            "answer-provenance.schema.json");
        var schema = JSchema.Parse(File.ReadAllText(schemaPath));
        JObject.Parse(envElement.GetRawText()).IsValid(schema, out IList<string> schemaErrors).Should().BeTrue(
            string.Join("; ", schemaErrors));
        return envelope;
    }

    private static async Task<JsonDocument> AssertReplayJsonRequestSucceedsAsync(
        HttpClient client,
        McpReplayableRequest recorded,
        string expectedProperty)
    {
        using var response = await client.GetAsync(BuildReplayUri(recorded));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse($"replayed request returned error envelope: {body}");
        doc.RootElement.TryGetProperty(expectedProperty, out _).Should().BeTrue(body);
        return doc;
    }

    private static async Task AssertReceiptAccessControlAsync(
        ReceiptAccessClients clients,
        McpAnswerProvenanceEnvelope envelope)
    {
        var uri = McpResourceUris.ProvenanceReceiptUri(envelope.ReceiptId);
        var ownerRead = await ReadMcpResourceAsync(clients.Owner, uri);
        ownerRead.TryGetProperty("error", out _).Should().BeFalse(ownerRead.GetRawText());
        var receiptJson = ownerRead.GetProperty("result").GetProperty("contents")[1].GetProperty("text").GetString()!;
        using var receiptDoc = JsonDocument.Parse(receiptJson);
        receiptDoc.RootElement.GetProperty("receiptId").GetString().Should().Be(envelope.ReceiptId);
        receiptDoc.RootElement.GetProperty("resultDigest").GetString().Should().Be(envelope.ResultDigest);

        var peerRead = await ReadMcpResourceAsync(clients.SameTenantPeer, uri);
        peerRead.TryGetProperty("error", out _).Should().BeTrue("peer caller must not read another caller's receipt");

        var crossTenantRead = await ReadMcpResourceAsync(clients.CrossTenantCaller, uri);
        crossTenantRead.TryGetProperty("error", out _).Should().BeTrue("cross-tenant caller must not read receipt");

        var adminRead = await ReadMcpResourceAsync(clients.SameTenantAdmin, uri);
        adminRead.TryGetProperty("error", out _).Should().BeFalse(adminRead.GetRawText());
    }

    private static string BuildReplayUri(McpReplayableRequest request)
        => string.IsNullOrEmpty(request.QueryCanonical)
            ? request.Path
            : $"{request.Path}?{request.QueryCanonical}";

    private static async Task<JsonElement> CallMcpToolAsync(HttpClient client, string toolName, string argumentsJson)
    {
        var body = $"{{\"jsonrpc\":\"2.0\",\"id\":\"prov-call\",\"method\":\"tools/call\",\"params\":{{\"name\":\"{toolName}\",\"arguments\":{argumentsJson}}}}}";
        using var doc = await SendMcpJsonRpcAsync(client, body);
        doc.RootElement.TryGetProperty("error", out var error).Should().BeFalse(
            error.ValueKind == JsonValueKind.Undefined ? string.Empty : error.GetRawText());
        return doc.RootElement.GetProperty("result").Clone();
    }

    private static async Task<JsonElement> ReadMcpResourceAsync(HttpClient client, string uri)
    {
        var body = $"{{\"jsonrpc\":\"2.0\",\"id\":\"prov-read\",\"method\":\"resources/read\",\"params\":{{\"uri\":\"{uri}\"}}}}";
        using var doc = await SendMcpJsonRpcAsync(client, body);
        return doc.RootElement.Clone();
    }

    private static async Task<JsonDocument> SendMcpJsonRpcAsync(HttpClient client, string jsonBody)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
            },
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await client.SendAsync(request);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        return JsonDocument.Parse(payload);
    }

    private HttpClient CreateClient(TestCaller caller) => CreateClient(_fixture, caller);

    private static HttpClient CreateClient(WebAppFixture fixture, TestCaller caller) => fixture.CreateClient(client =>
    {
        client.DefaultRequestHeaders.Add(ProvenanceAuthHandler.UserHeader, caller.Subject);
        client.DefaultRequestHeaders.Add(ProvenanceAuthHandler.TenantHeader, caller.TenantId);
        client.DefaultRequestHeaders.Add(ProvenanceAuthHandler.RolesHeader, caller.Roles);
    });

    private readonly record struct TestCaller(string Subject, string TenantId, string Roles);

    private sealed class ReceiptAccessClients
    {
        public required HttpClient Owner { get; init; }

        public required HttpClient SameTenantPeer { get; init; }

        public required HttpClient CrossTenantCaller { get; init; }

        public required HttpClient SameTenantAdmin { get; init; }
    }

    private sealed class AdmitEveryOperatorRequest : IOperatorAuthorizationEvaluator
    {
        public Task<AccessDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            OperatorAuthorizationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(AccessDecision.Allowed("provenance replay test fixture"));
    }

    private sealed class ProvenanceAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ProvenanceReplayAuth";
        public const string UserHeader = "X-Prov-User";
        public const string TenantHeader = "X-Prov-Tenant";
        public const string RolesHeader = "X-Prov-Roles";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var users)
                || users.FirstOrDefault() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var tenant = Request.Headers.TryGetValue(TenantHeader, out var tenants) && tenants.FirstOrDefault() is { Length: > 0 } t
                ? t
                : "default";
            var tenantClaim = new Claim(CanonicalSecurityActor.EffectiveTenantClaim, tenant);
            tenantClaim.Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, user),
                new(ClaimTypes.NameIdentifier, user),
                new("sub", user),
                new("iss", "https://issuer.test"),
                new("tenant_id", tenant),
                tenantClaim,
            };
            if (Request.Headers.TryGetValue(RolesHeader, out var roles))
            {
                foreach (var role in roles.ToString()
                             .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    claims.Add(new Claim(ClaimTypes.Role, role));
                    claims.Add(new Claim("roles", role));
                }
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
