// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Security.Admission;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Security;
using Honua.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.StudioAi;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class StudioAiProxyEndpointsTests(
    StudioAiProxyEndpointsTests.AdminProxyHost adminHost,
    StudioAiProxyEndpointsTests.EndUserProxyHost endUserHost)
    : IClassFixture<StudioAiProxyEndpointsTests.AdminProxyHost>,
        IClassFixture<StudioAiProxyEndpointsTests.EndUserProxyHost>
{
    private const int MaximumRequestBytes = 1_048_576;
    private const string ProviderName = "test-openai";
    private const string Issuer = "https://studio-idp.example.com";
    private const string Audience = "honua-studio-client-id";
    private const string SigningKey = "studio-ai-proxy-test-signing-key-at-least-32-characters";
    private readonly ProxyHost _admin = adminHost.Borrow();
    private readonly ProxyHost _endUser = endUserHost.Borrow();
    private readonly WebAppFixture _fixture = adminHost.Fixture;
    private readonly CapturingAuditLog _audit = adminHost.Audit;

    // One application per end-user authorization setting serves every case. Each case borrows the host,
    // which empties the captured audit log and clears any admission denial or financial setup, so a case
    // sees only its own audit events and admission outcome; admission counters are read relative to the
    // case's start.
    // Cases mint their own tokens, keys and sessions. The admin cases share one subject and send about
    // 19 chat requests per class run, below the chat endpoint's 30 requests per minute (the rate-limit
    // counters are process-wide, as they were with one host per case).
    public abstract class ProxyHost : IAsyncLifetime
    {
        internal CapturingAuditLog Audit { get; } = new();

        internal WebAppFixture Fixture { get; private set; } = null!;

        internal RecordingAiAdmission Admission
            => (RecordingAiAdmission)Fixture.Services.GetRequiredService<IAiExecutionAdmission>();

        public Task InitializeAsync()
        {
            Fixture = new WebAppFixture()
                .ConfigureServices(services =>
                {
                    services.RemoveAll<IAuditLog>();
                    services.AddSingleton<IAuditLog>(Audit);
                })
                .ConfigureWebHost(builder => ConfigureHost(builder, EndUserAuthorizationEnabled));
            return Fixture.InitializeAsync();
        }

        public Task DisposeAsync() => Fixture.DisposeAsync();

        protected abstract bool EndUserAuthorizationEnabled { get; }

        internal ProxyHost Borrow()
        {
            var admission = Admission;
            admission.DenialCode = null;
            admission.Financial = false;
            admission.FinancialBasis = null;
            admission.FinancialUsage.Clear();
            Audit.Recorded.Clear();
            return this;
        }
    }

    public sealed class AdminProxyHost : ProxyHost
    {
        protected override bool EndUserAuthorizationEnabled => false;
    }

    public sealed class EndUserProxyHost : ProxyHost
    {
        protected override bool EndUserAuthorizationEnabled => true;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    public async Task GetCapabilities_Anonymous_Returns401()
    {
        var client = _fixture.CreateClient();

        var response = await client.GetAsync("/api/v1/studio/ai/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    public async Task GetCapabilities_Admin_ReturnsConfiguredProvider()
    {
        var client = _fixture.CreateAdminClient();

        var response = await client.GetAsync("/api/v1/studio/ai/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("enabled").GetBoolean().Should().BeTrue();
        data.GetProperty("defaultProvider").GetString().Should().Be(ProviderName);

        var providers = data.GetProperty("providers");
        providers.GetArrayLength().Should().Be(1);
        var provider = providers[0];
        provider.GetProperty("provider").GetString().Should().Be(ProviderName);
        provider.GetProperty("kind").GetString().Should().Be("openai");
        provider.GetProperty("isDefault").GetBoolean().Should().BeTrue();
        provider.GetProperty("configured").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_ContentLengthOneByteOverLimit_Returns413BeforeAuditOrProviderPhase()
    {
        var client = _fixture.CreateAdminClient();
        using var content = new ByteArrayContent(new byte[MaximumRequestBytes + 1]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        _audit.Recorded.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_ChunkedOneByteOverLimit_Returns413BeforeAuditOrProviderPhase()
    {
        var client = _fixture.CreateAdminClient();
        using var stream = new MemoryStream(new byte[MaximumRequestBytes + 1]);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        _audit.Recorded.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("application/octet-stream")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_UnsupportedContentType_Returns415BeforeReadingOrAuditing(string? contentType)
    {
        var client = _fixture.CreateAdminClient();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(
            """{"messages":[{"role":"user","content":"hi"}]}"""));
        if (contentType is not null)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        _audit.Recorded.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task StudioAiProxy_FlagOff_AuthenticatedNonAdminBearerReturns403()
    {
        using var client = CreateBearerClient(
            _fixture,
            CreateToken("studio-user-disabled", tenantId: "studio-tenant"));

        using var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
        using var chatResponse = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            model = "unapproved-model",
            messages = new[] { new { role = "user", content = "hi" } }
        });

        capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        chatResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertEndUserModeDisabledProblemAsync(capabilitiesResponse);
        await AssertEndUserModeDisabledProblemAsync(chatResponse);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task StudioAiProxy_FlagOn_SameNonAdminBearerReachesProxyAndMcpDiscovery()
    {
        var audit = _endUser.Audit;
        var fixture = _endUser.Fixture;
        var token = CreateToken("studio-user-enabled", tenantId: "studio-tenant");
        using var client = CreateBearerClient(fixture, token);

        using var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
        capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var chatResponse = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = "hi" } }
        });
        chatResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        chatResponse.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        (await chatResponse.Content.ReadAsStringAsync()).Should().Contain("event: error");

        using var initializeResponse = await client.SendAsync(BuildMcpRequest(
            """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"studio-auth-test","version":"1.0.0"}}}
            """));
        initializeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        initializeResponse.Headers.TryGetValues("Mcp-Session-Id", out var sessionIds).Should().BeTrue();
        var sessionId = sessionIds!.Single();

        using var toolsResponse = await client.SendAsync(BuildMcpRequest(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId));
        toolsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var toolsDocument = JsonDocument.Parse(await toolsResponse.Content.ReadAsStringAsync());
        toolsDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        toolsDocument.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength().Should().BeGreaterThan(0);

        var chatAudit = audit.Recorded.Should().ContainSingle(e => e.Action == "studio_ai.chat").Subject;
        chatAudit.Actor.Should().Be(
            "bearer:subject:https%3A%2F%2Fstudio-idp.example.com:studio-user-enabled");
        chatAudit.ActorType.Should().Be(AuditActorType.UserId);
        chatAudit.Details.Should().Contain("\"model\":\"test-model\"");
        chatAudit.Details.Should().NotContain("unapproved-model",
            "non-admin callers are pinned to the operator-configured model");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task StudioAiProxy_FlagOn_NonAdminCannotRequestCertifiedTranscript()
    {
        var fixture = _endUser.Fixture;
        using var client = CreateBearerClient(
            fixture,
            CreateToken("studio-user-enabled", tenantId: "studio-tenant"));

        using var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            certification = new
            {
                candidateId = "candidate-7",
                releaseId = "release-9",
                endpointIdentity = "honua.example/api/v1/studio/ai/chat",
                actionId = "compose-map",
                runNonce = "unique-run-nonce"
            },
            messages = new[] { new { role = "user", content = "must not be signed" } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_AmbiguousRawJson_Returns400BeforeProviderOrAudit()
    {
        using var client = _fixture.CreateAdminClient();
        string[] fixtures =
        [
            "{\"messages\":[{\"role\":\"user\",\"content\":\"one\"}],\"messages\":[{\"role\":\"user\",\"content\":\"two\"}]}",
            "{\"messages\":[{\"role\":\"user\",\"content\":\"one\",\"content\":\"two\"}]}",
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"tools\":[{\"name\":\"lookup\",\"inputSchema\":{\"type\":\"object\",\"type\":\"array\"}}]}",
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"certification\":{\"candidateId\":\"one\",\"candidateId\":\"two\"}}",
            "{\"Messages\":[{\"role\":\"user\",\"content\":\"one\"}],\"messages\":[{\"role\":\"user\",\"content\":\"two\"}]}"
        ];

        foreach (var rawJson in fixtures)
        {
            using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, rawJson);
            (await response.Content.ReadAsStringAsync()).Should().Contain("Duplicate JSON property", rawJson);
        }

        _audit.Recorded.Should().BeEmpty("ambiguous input is rejected before a provider call exists to audit");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_NonJsonContentType_Returns415BeforeProviderOrAudit()
    {
        using var client = _fixture.CreateAdminClient();
        using var content = new StringContent(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}",
            Encoding.UTF8,
            "text/plain");

        using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        _audit.Recorded.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task Chat_OpaqueJsonAllowsCaseDistinctPropertyNames()
    {
        using var client = _fixture.CreateAdminClient();
        using var content = new StringContent(
            "{\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"tools\":[{\"name\":\"lookup\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"id\":{},\"ID\":{}}}}]}",
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync("/api/v1/studio/ai/chat", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("event: error");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task StudioAiProxy_FlagOn_ClientCredentialsBearerReturns403()
    {
        var audit = _endUser.Audit;
        var fixture = _endUser.Fixture;
        var token = CreateToken(
            "studio-machine",
            isClientCredentials: true,
            tenantId: "studio-tenant");
        using var client = CreateBearerClient(fixture, token);

        using var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
        using var chatResponse = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = "hi" } }
        });

        capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        chatResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertInteractivePrincipalRequiredProblemAsync(capabilitiesResponse);
        await AssertInteractivePrincipalRequiredProblemAsync(chatResponse);
        audit.Recorded.Should().HaveCount(2);
        audit.Recorded.Should().OnlyContain(auditEvent =>
            auditEvent.Action == "studio.lifecycle" &&
            auditEvent.Outcome == AuditOutcome.Denied &&
            auditEvent.Details == "{\"code\":\"studio_authorization/interactive_principal_required\"}");
        audit.Recorded.Should().NotContain(auditEvent => auditEvent.Action == "studio_ai.chat",
            "a client-credentials bearer must be denied before any model-provider call begins");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task StudioAiProxy_FlagOn_NonAdminScopedApiKeyReturns403()
    {
        var audit = _endUser.Audit;
        var fixture = _endUser.Fixture;
        var apiKeyStore = fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var scopedKey = await apiKeyStore.CreateAsync(
            "studio-ai-unrelated-key",
            ["studio:enduser"],
            null,
            null,
            CancellationToken.None);
        using var client = fixture.CreateClient(
            options => options.DefaultRequestHeaders.Add("X-API-Key", scopedKey.Key));

        using var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
        using var chatResponse = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = "hi" } }
        });

        capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        chatResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertInteractivePrincipalRequiredProblemAsync(capabilitiesResponse);
        await AssertInteractivePrincipalRequiredProblemAsync(chatResponse);
        audit.Recorded.Should().HaveCount(2);
        audit.Recorded.Should().OnlyContain(auditEvent =>
            auditEvent.Action == "studio.lifecycle" &&
            auditEvent.Outcome == AuditOutcome.Denied &&
            auditEvent.Details == "{\"code\":\"studio_authorization/interactive_principal_required\"}");
        audit.Recorded.Should().NotContain(auditEvent => auditEvent.Action == "studio_ai.chat",
            "an unrelated API key must be denied before any model-provider call begins");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public void PostChat_RetainsThirtyRequestsPerMinuteRateLimit()
    {
        var chatEndpoint = _fixture.Services
            .GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(endpoint => string.Equals(
                endpoint.RoutePattern.RawText,
                "/api/v{version:apiVersion}/studio/ai/chat",
                StringComparison.Ordinal));

        var rateLimit = chatEndpoint.Metadata.GetMetadata<RateLimitAttribute>();
        rateLimit.Should().NotBeNull();
        rateLimit!.RequestsPerMinute.Should().Be(30);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_Anonymous_Returns401()
    {
        var client = _fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = "hi" } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_UnknownProvider_Returns400AndDoesNotAudit()
    {
        var client = _fixture.CreateAdminClient();
        _audit.Recorded.Clear();

        var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            provider = "does-not-exist",
            messages = new[] { new { role = "user", content = "hi" } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("code").GetString().Should().Be("studio_ai/provider_not_configured");
        _audit.Recorded.Should().NotContain(e => e.Action == "studio_ai.chat",
            because: "a request that never resolves to a configured provider has no action to attribute");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/studio/ai/capabilities")]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task UnapprovedDisclosure_ReportsUnconfiguredCapabilityAndReturns400WithDisclosureDeniedCode()
    {
        var audit = new CapturingAuditLog();
        var fixture = CreateUnapprovedBedrockFixture(audit);
        try
        {
            await fixture.InitializeAsync();
            var client = fixture.CreateAdminClient();

            var capabilitiesResponse = await client.GetAsync("/api/v1/studio/ai/capabilities");
            capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var capsDoc = JsonDocument.Parse(await capabilitiesResponse.Content.ReadAsStringAsync());
            var bedrock = capsDoc.RootElement.GetProperty("data").GetProperty("providers").EnumerateArray()
                .Single(p => p.GetProperty("provider").GetString() == "bedrock");
            bedrock.GetProperty("configured").GetBoolean().Should().BeFalse();

            var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
            {
                provider = "bedrock",
                messages = new[] { new { role = "user", content = "aloha" } }
            });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("code").GetString().Should().Be("studio_ai/disclosure_denied");
            document.RootElement.GetProperty("detail").GetString().Should().Contain("disclosure");
            audit.Recorded.Should().NotContain(e => e.Action == "studio_ai.chat",
                because: "disclosure refusal occurs before provider invocation");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateUnapprovedBedrockFixture(CapturingAuditLog audit)
        => new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            })
            .ConfigureWebHost(builder =>
            {
                ConfigureHost(builder, endUserAuthorizationEnabled: false);
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["StudioAiProxy:DefaultProvider"] = "bedrock",
                        ["StudioAiProxy:Providers:bedrock:Kind"] = "bedrock",
                        ["StudioAiProxy:Providers:bedrock:Model"] = "us.anthropic.claude-sonnet-4-6",
                        ["StudioAiProxy:Providers:bedrock:Region"] = "us-east-1",
                    });
                });
            });

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_OverDefaultPromptLimit_Returns400ProblemNamingTheLimit()
    {
        // The host leaves StudioAiProxy:MaxPromptCharacters at its default.
        var limit = new Honua.Ai.StudioAiProxy.StudioAiProxyConfiguration().MaxPromptCharacters;
        var client = _fixture.CreateAdminClient();
        _audit.Recorded.Clear();

        var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = new string('x', limit + 1) } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        document.RootElement.GetProperty("code").GetString().Should().Be("studio_ai/invalid_request");
        document.RootElement.GetProperty("detail").GetString().Should().Be(
            $"Request content exceeds the configured limit of {limit} characters.");
        _audit.Recorded.Should().NotContain(e => e.Action == "studio_ai.chat",
            because: "an over-limit request is refused before any provider call");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_KnownButUnreachableProvider_StreamsErrorEventAndRecordsOneFailureAudit()
    {
        var apiKeyStore = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var adminKey = await apiKeyStore.CreateAsync(
            "studio-ai-audit-admin",
            ["admin:write"],
            null,
            null,
            CancellationToken.None);
        using var client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", adminKey.Key));
        _audit.Recorded.Clear();

        var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            messages = new[] { new { role = "user", content = "hi" } }
        });

        // The request named a real, configured provider, so the SSE response headers are already
        // committed by the time the (unreachable) provider call fails — the failure surfaces as an
        // `error` frame in a 200 SSE body, not as an HTTP error status. The connection failure
        // happens before any bytes come back from the provider, so `message_start` (emitted only
        // once a response is actually received) never fires — just the terminal `error` frame.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("event: error");

        var chatAudits = _audit.Recorded.Where(e => e.Action == "studio_ai.chat").ToList();
        chatAudits.Should().ContainSingle("exactly one audit record must be written per call, success or failure");
        var audit = chatAudits[0];
        audit.EventType.Should().Be(AuditEventType.AdminAction);
        audit.ResourceType.Should().Be("studio_ai_provider");
        audit.ResourceId.Should().Be(ProviderName);
        audit.Outcome.Should().Be(AuditOutcome.Failure);
        audit.Actor.Should().Be($"apikey:api-key:{adminKey.Record.Id:D}");
        audit.ActorType.Should().Be(AuditActorType.ApiKey);
        audit.Details.Should().Contain("\"kind\":\"openai\"");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_CertificationWithoutSigningKey_FailsClosedWithTypedSseError()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        {
            certification = new
            {
                candidateId = "candidate-7",
                releaseId = "release-9",
                endpointIdentity = "honua.example/api/v1/studio/ai/chat",
                actionId = "compose-map",
                runNonce = "unique-run-nonce"
            },
            messages = new[] { new { role = "user", content = "must be signed" } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("event: error");
        body.Should().Contain("studio_ai/provenance_signing_unavailable");
        body.Should().NotContain("event: message_start",
            "a certification call must refuse before dispatch when no signing key is available");
        body.Should().NotContain("event: transcript_provenance");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task PostChat_SuppliedSession_BindsToVerifiedOwnerBeforeAdmissionOrSse()
    {
        var fixture = _endUser.Fixture;
        using var owner = CreateBearerClient(fixture, CreateToken("session-owner", tenantId: "tenant"));
        using var other = CreateBearerClient(fixture, CreateToken("different-owner", tenantId: "tenant"));
        using var initialized = await owner.SendAsync(BuildMcpRequest(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"admission-test","version":"1"}}}"""));
        initialized.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = initialized.Headers.GetValues("Mcp-Session-Id").Single();
        var admission = _endUser.Admission;
        var before = admission.Acquired;
        var sentBefore = admission.Sent;
        other.DefaultRequestHeaders.Add("Mcp-Session-Id", session);
        using var mismatch = await other.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        { messages = new[] { new { role = "user", content = "test" } } });
        mismatch.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        admission.Acquired.Should().Be(before);
        admission.Sent.Should().Be(sentBefore);
        other.DefaultRequestHeaders.Remove("Mcp-Session-Id");
        other.DefaultRequestHeaders.Add("Mcp-Session-Id", "unknown-session");
        using var unknown = await other.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        { messages = new[] { new { role = "user", content = "test" } } });
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        admission.Acquired.Should().Be(before);
        owner.DefaultRequestHeaders.Add("Mcp-Session-Id", session);
        using var accepted = await owner.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        { messages = new[] { new { role = "user", content = "test" } } });
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        admission.Acquired.Should().Be(before + 1);
        admission.Sent.Should().Be(sentBefore + 1);
    }

    [IntegrationTheory]
    [InlineData("budget_exceeded", HttpStatusCode.TooManyRequests)]
    [InlineData("uninitialized", HttpStatusCode.ServiceUnavailable)]
    [InlineData("stopped", HttpStatusCode.ServiceUnavailable)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable)]
    [Endpoint("POST /api/v1/studio/ai/chat")]
    public async Task PostChat_AdmissionDenied_ReturnsProblemBeforeSseOrProviderSend(string code, HttpStatusCode expectedStatus)
    {
        var admission = _admin.Admission;
        var sentBefore = admission.Sent;
        admission.DenialCode = code;
        using var client = _fixture.CreateAdminClient();
        using var response = await client.PostAsJsonAsync("/api/v1/studio/ai/chat", new
        { messages = new[] { new { role = "user", content = "test" } } });
        response.StatusCode.Should().Be(expectedStatus);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Headers.RetryAfter.Should().NotBeNull();
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be(code);
        admission.Sent.Should().Be(sentBefore);
        _audit.Recorded.Should().NotContain(entry => entry.Action == "studio_ai.chat");
    }

    private static void ConfigureHost(IWebHostBuilder builder, bool endUserAuthorizationEnabled)
    {
        // WebAppFixture's common host settings enable a dev-auth bypass
        // (HONUA_DEV_AUTH=true) that auto-authenticates every request as admin in the
        // "Test" environment. Disable it so every role assertion reflects the credential
        // actually sent by the test client.
        builder.UseEnvironment("Test");
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        builder.UseSetting(
            "Studio:EndUserAuthorization:Enabled",
            endUserAuthorizationEnabled ? "true" : "false");
        builder.UseSetting("Oidc:Enabled", "true");
        builder.UseSetting("Oidc:RequireHttps", "true");
        builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
        builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
        builder.UseSetting("Oidc:Generic:Enabled", "true");
        builder.UseSetting("Oidc:Generic:Authority", Issuer);
        builder.UseSetting("Oidc:Generic:ClientId", Audience);
        builder.UseSetting("Oidc:Generic:DisplayName", "Studio test IdP");

        builder.ConfigureServices(services => services.AddSingleton<IAiExecutionAdmission, RecordingAiAdmission>());
        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiExecutionAdmission:DeploymentId"] = "test-deployment",
                ["StudioAiProxy:Enabled"] = "true",
                ["StudioAiProxy:DefaultProvider"] = ProviderName,
                [$"StudioAiProxy:Providers:{ProviderName}:Kind"] = "openai",
                // Port 1 is a privileged port nothing listens on in the test sandbox, so the
                // adapter's HTTP call fails fast (connection refused) instead of hanging.
                [$"StudioAiProxy:Providers:{ProviderName}:Endpoint"] = "http://127.0.0.1:1/v1",
                [$"StudioAiProxy:Providers:{ProviderName}:Model"] = "test-model",
                [$"StudioAiProxy:Providers:{ProviderName}:ApiKey"] = "test-key",
                [$"StudioAiProxy:Providers:{ProviderName}:TimeoutSeconds"] = "5"
            });
        });
    }

    private static HttpClient CreateBearerClient(WebAppFixture fixture, string token)
        => fixture.CreateClient(client =>
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token));

    private static string CreateToken(
        string subject,
        bool isClientCredentials = false,
        string? tenantId = null)
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim>
        {
            new("sub", subject),
            new("name", "Studio Test User"),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        if (isClientCredentials)
        {
            // Some external IdPs omit nonstandard grant markers from client-credentials
            // access tokens and may still emit a weak amr=pwd claim. That evidence must not
            // be promoted to an interactive Studio session.
            claims.Add(new Claim("amr", "pwd"));
        }
        else
        {
            claims.Add(new Claim("sid", $"session-{subject}"));
            claims.Add(new Claim(
                "auth_time",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(
                    System.Globalization.CultureInfo.InvariantCulture)));
        }

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpRequestMessage BuildMcpRequest(string json, string? sessionId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(sessionId))
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    private static async Task AssertEndUserModeDisabledProblemAsync(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("code").GetString().Should().Be(
            "studio_authorization/end_user_mode_disabled");
    }

    private static async Task AssertInteractivePrincipalRequiredProblemAsync(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("code").GetString().Should().Be(
            "studio_authorization/interactive_principal_required");
    }

    internal sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Recorded { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Recorded.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }
}
