// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Guardrails;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Studio;
using Honua.ControlPlane;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Db.Postgres.Features.Publishing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Server.Features.Operations;
using Honua.Server.Tests.Features.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Features.Studio;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed partial class StudioPublicationSelfApprovalTests : IAsyncLifetime
{
    private const string Issuer = AdminAuthEndpointsTests.TestOidcIssuer;
    private const string Audience = AdminAuthEndpointsTests.TestOidcAudience;
    private const string SigningKey = "studio-publication-self-approval-signing-key-at-least-32-chars";
    private const string Tenant = "tenant-a";
    private const string HumanSessionRequired = "Human approval requires";

    private readonly WebAppFixture _fixture = PostgresJobHost.Create();
    private readonly AdminAuthEndpointsTests.StubHttpClientFactory _identityProvider = AdminAuthEndpointsTests.CreateStubFactory();
    private string _denialAuditMode = "ok";

    public async Task InitializeAsync()
    {
        HumanApprovalHttpClient.Configure(_fixture, _identityProvider)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                // Authentication must be decided by the presented credential only: the dev-auth
                // bypass would hand the proposer and the approver the same identity.
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting("Studio:EndUserAuthorization:Enabled", "true");

                // Symmetric-key generic OIDC provider so issuer-bearing tokens are minted and
                // validated in-process without a live IdP.
                builder.UseSetting("Oidc:Enabled", "true");
                builder.UseSetting("Oidc:RequireHttps", "true");
                builder.UseSetting("Oidc:TokenValidation:SymmetricSigningKey", SigningKey);
                builder.UseSetting("Oidc:TokenValidation:EnableTokenReplayProtection", "false");
                builder.UseSetting("Oidc:TokenValidation:ValidateIssuer", "true");
                builder.UseSetting("Oidc:TokenValidation:ValidateAudience", "true");
                builder.UseSetting("Oidc:TokenValidation:ValidateIssuerSigningKey", "true");
                builder.UseSetting("Oidc:Generic:Enabled", "true");
                builder.UseSetting("Oidc:Generic:Authority", Issuer);
                builder.UseSetting("Oidc:Generic:ClientId", Audience);
                builder.UseSetting("Oidc:Generic:DisplayName", "Test IdP");
            })
            .ConfigureServices(services =>
            {
                var originalAudit = services.Last(item => item.ServiceType == typeof(IAuditLog));
                services.RemoveAll<IAuditLog>();
                services.AddScoped<IAuditLog>(provider => new DenialAuditSwitch(
                    (IAuditLog)(originalAudit.ImplementationInstance
                        ?? originalAudit.ImplementationFactory?.Invoke(provider)
                        ?? ActivatorUtilities.CreateInstance(provider, originalAudit.ImplementationType!)),
                    () => _denialAuditMode));
                ConfigurePostgresPublicationStores(services);
                // The independent operator gate remains admitted while the human channel is verified.
                services.RemoveAll<IOperatorAuthorizationEvaluator>();
                services.AddSingleton<IOperatorAuthorizationEvaluator, AllowAllOperatorAuthorizationEvaluator>();
            });
        await _fixture.InitializeAsync();
        await StudioPostgresTestSchema.ApplyAsync(_fixture);
        PostgresJobHost.AssertPostgresJobs(_fixture);
        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IOperationInstanceStore>()
            .Should().BeOfType<PostgresOperationInstanceStore>();
        scope.ServiceProvider.GetRequiredService<IOperationProposalStore>()
            .Should().BeOfType<PostgresOperationProposalStore>();
    }

    private void ConfigurePostgresPublicationStores(IServiceCollection services)
    {
        // Test hosts normally use volatile operation instances. Bind the production
        // store so approval replay can recover the original instance after restart.
        services.RemoveAll<IOperationInstanceStore>();
        services.AddSingleton<IOperationInstanceStore>(provider =>
            provider.GetRequiredService<PostgresOperationInstanceStore>());
        services.RemoveAll<IStudioPackageStore>();
        services.AddScoped<IStudioPackageStore>(provider => new PostgresStudioPackageStore(
            provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
            _fixture.CurrentSchema ?? throw new InvalidOperationException("Missing fixture schema.")));
        services.RemoveAll<IContentPublicationStore>();
        services.AddScoped<IContentPublicationStore>(provider => new PostgresContentPublicationStore(
            provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
            _fixture.CurrentSchema ?? throw new InvalidOperationException("Missing fixture schema.")));
    }

    public async Task DisposeAsync()
    {
        using var identityProvider = _identityProvider;
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /mcp tools/call honua_studio_propose_publication")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    public async Task ApproveProposal_IssuerBearingRequesterBearer_RequiresHumanSession()
    {
        const string subject = "studio-proposer-alice";
        using var proposer = CreateBearerClient(CreateToken(subject));
        using var sameAdmin = CreateBearerClient(CreateToken(subject, administrator: true));

        var proposalId = await ProposeAsync(proposer);
        var recorded = await GetProposalAsync(sameAdmin, proposalId);
        recorded.GetProperty("requestedBy").GetString().Should().Be(
            $"bearer:subject:{Uri.EscapeDataString(Issuer)}:{subject}",
            "the Studio propose path records the issuer- and tenant-qualified owner key, not the raw subject");

        using var response = await sameAdmin.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", null);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().Contain(HumanSessionRequired);
        var after = await GetProposalAsync(sameAdmin, proposalId);
        after.GetProperty("status").GetString().Should().Be(
            "AwaitingApproval",
            "an unverified human decision must not move the publication pointer");
        // The detail response omits null members, so an unresolved proposal carries no resolver.
        (after.TryGetProperty("resolvedBy", out var resolvedBy) && resolvedBy.ValueKind != JsonValueKind.Null)
            .Should().BeFalse("an unverified human decision must not record a resolver");

        using var scope = _fixture.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IOperationProposalStore>().GetAsync(proposalId);
        var audits = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { ResourceId = proposalId, PageSize = 20 });
        var denial = audits.Items.Should().ContainSingle(item => item.Action == "operation.approval_denied").Subject;
        denial.Outcome.Should().Be(AuditOutcome.Denied);
        denial.Actor.Should().Be(subject);
        denial.CorrelationId.Should().Be(stored!.Audit.CorrelationId ?? proposalId);
        using var details = JsonDocument.Parse(denial.Details!);
        details.RootElement.GetProperty("reason").GetString().Should().Be("human_session_required");
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /mcp tools/call honua_studio_propose_publication")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_VerifiedHumanRequesterOrAnotherPerson_Succeeds(bool requesterApproves)
    {
        using var proposer = CreateBearerClient(CreateToken("studio-proposer-carol"));
        var humanSubject = requesterApproves ? "studio-proposer-carol" : "studio-approver-dave";
        using var approver = await HumanApprovalHttpClient.AuthenticateAsync(_fixture, _identityProvider, humanSubject, Tenant);

        // Four-eyes separation is enforced by default: self-approval is refused even for
        // human-initiated proposals unless Operations:Approval:AllowSelfApproval is opted in.
        var proposalId = requesterApproves
            ? await ProposeInteractivelyAsync(proposer, approver.Client)
            : await ProposeAsync(proposer);

        using var response = await approver.ApproveAsync(proposalId);
        var body = await response.Content.ReadAsStringAsync();

        if (requesterApproves)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain(HumanSessionRequired);
            using var admin = CreateBearerClient(CreateToken("studio-audit-check", administrator: true));
            (await GetProposalAsync(admin, proposalId)).GetProperty("status").GetString()
                .Should().Be("AwaitingApproval", "human self-approval must be refused by default");
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("status").GetString().Should().Be("Succeeded", body);
        document.RootElement.GetProperty("resolvedBy").GetString().Should().Contain(humanSubject);
        document.RootElement.GetProperty("approvalChannel").GetString().Should().Be("console-interactive-oidc");
        using var scope = _fixture.Services.CreateScope();
        var audits = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { ResourceId = proposalId, PageSize = 20 });
        audits.Items.Should().NotContain(item => item.Action == "operation.approval_denied");
    }

    [IntegrationTest]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /mcp tools/call honua_studio_propose_publication")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_McpOidcSamePersonSelfApproval_IsRefused()
    {
        const string subject = "studio-proposer-carol-sod";
        using var proposer = CreateBearerClient(CreateToken(subject));
        using var sameHuman = await HumanApprovalHttpClient.AuthenticateAsync(_fixture, _identityProvider, subject, Tenant);

        var proposalId = await ProposeAsync(proposer);

        using var response = await sameHuman.ApproveAsync(proposalId);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().Contain(HumanSessionRequired);
        using var admin = CreateBearerClient(CreateToken("studio-audit-check", administrator: true));
        (await GetProposalAsync(admin, proposalId)).GetProperty("status").GetString()
            .Should().Be("AwaitingApproval", "cross-channel OIDC self-approval of an MCP proposal must be refused");
    }

    private async Task<string> ProposeInteractivelyAsync(HttpClient versionAuthor, HttpClient interactiveSession)
    {
        var (version, packageKey) = await SaveVersionAsync(versionAuthor);
        var overrides = _fixture.Services.GetRequiredService<IOptions<GuardrailLadderOptions>>().Value.Overrides;
        var hadPrevious = overrides.TryGetValue(nameof(OperationClass.StudioDraftMutation), out var previous);
        overrides[nameof(OperationClass.StudioDraftMutation)] = nameof(GuardrailTier.RequiresApproval);
        try
        {
            var itemId = version.GetProperty("itemId").GetGuid();
            var versionId = version.GetProperty("versionId").GetGuid();
            var requestUri = $"/api/v1/studio/content-items/{itemId:D}/versions/{versionId:D}/publish-requests";
            using var response = await interactiveSession.PostAsJsonAsync(
                requestUri,
                new { intent = new { route = $"/studio/{packageKey}", visibility = "personal" } });
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("data").GetProperty("proposalId").GetString()!;
        }
        finally
        {
            if (hadPrevious)
            {
                overrides[nameof(OperationClass.StudioDraftMutation)] = previous!;
            }
            else
            {
                overrides.Remove(nameof(OperationClass.StudioDraftMutation));
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /mcp tools/call honua_studio_propose_publication")]
    public async Task ApplyApprovedProposal_AssertedActorWithoutHumanRequest_GatewayRefuses()
    {
        const string subject = "studio-proposer-erin";
        using var proposer = CreateBearerClient(CreateToken(subject));
        using var sameAdmin = CreateBearerClient(CreateToken(subject, administrator: true));
        var proposalId = await ProposeAsync(proposer);
        var requestedBy = (await GetProposalAsync(sameAdmin, proposalId)).GetProperty("requestedBy").GetString()!;
        var gateway = _fixture.Services.GetRequiredService<IOperationGateway>();

        var act = () => gateway.ApplyApprovedProposalAsync(
            proposalId,
            new OperationProposalApprovalContext
            {
                ApprovedBy = requestedBy,
                TenantId = Tenant,
            });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"{HumanSessionRequired}*");
        (await GetProposalAsync(sameAdmin, proposalId)).GetProperty("status").GetString()
            .Should().Be("AwaitingApproval");
        using var scope = _fixture.Services.CreateScope();
        var audits = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { ResourceId = proposalId, PageSize = 20 });
        audits.Items.Should().ContainSingle(item => item.Action == "operation.approval_denied");
    }

    [IntegrationTest]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /api/v1/studio/content-items/{itemId}/versions/{versionId}/publish-requests")]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    [Endpoint("GET /api/v1/studio/published/{*route}")]
    public async Task RestPublication_WithoutRedis_SurvivesRestartAndRequiresHumanApproval()
    {
        using var proposer = CreateBearerClient(CreateToken("postgres-publication-author"));
        var (version, packageKey) = await SaveVersionAsync(proposer);
        // REST publication follows the configured guardrail; exercise its approval-required
        // path rather than Pro's default direct-execution policy.
        _fixture.Services.GetRequiredService<IOptions<GuardrailLadderOptions>>().Value
            .Overrides[nameof(OperationClass.StudioDraftMutation)] = nameof(GuardrailTier.RequiresApproval);
        var itemId = version.GetProperty("itemId").GetGuid();
        var versionId = version.GetProperty("versionId").GetGuid();
        var route = $"/studio/{packageKey}";
        var requestUri = $"/api/v1/studio/content-items/{itemId:D}/versions/{versionId:D}/publish-requests";
        using var request = await proposer.PostAsJsonAsync(requestUri,
            new { intent = new { route, visibility = "public" } });
        var body = await request.Content.ReadAsStringAsync();
        request.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        using var document = JsonDocument.Parse(body);
        var proposalId = document.RootElement.GetProperty("data").GetProperty("proposalId").GetString()!;

        using (var anonymous = _fixture.CreateClient())
        {
            using var pending = await anonymous.GetAsync($"/api/v1/studio/published{route}");
            pending.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var approve = await anonymous.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", null);
            approve.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            using var mutate = await anonymous.PostAsJsonAsync(requestUri,
                new { intent = new { route, visibility = "public" } });
            mutate.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        await _fixture.RestartHostAsync();
        PostgresJobHost.AssertPostgresJobs(_fixture);
        using var admin = CreateBearerClient(CreateToken("postgres-publication-admin", administrator: true));
        (await GetProposalAsync(admin, proposalId)).GetProperty("status").GetString().Should().Be("AwaitingApproval");
        using var approver = await HumanApprovalHttpClient.AuthenticateAsync(
            _fixture, _identityProvider, "postgres-publication-approver", Tenant);
        using var approval = await approver.ApproveAsync(proposalId);
        var approvalBody = await approval.Content.ReadAsStringAsync();
        approval.StatusCode.Should().Be(HttpStatusCode.OK, approvalBody);
        using var approved = JsonDocument.Parse(approvalBody);
        approved.RootElement.GetProperty("status").GetString().Should().Be("Succeeded", approvalBody);

        await _fixture.RestartHostAsync();
        PostgresJobHost.AssertPostgresJobs(_fixture);
        using var reader = _fixture.CreateClient();
        using var publication = await reader.GetAsync($"/api/v1/studio/published{route}?includeSources=true");
        var publicationBody = await publication.Content.ReadAsStringAsync();
        publication.StatusCode.Should().Be(HttpStatusCode.OK, publicationBody);
        using var published = JsonDocument.Parse(publicationBody);
        var data = published.RootElement.GetProperty("data");
        data.GetProperty("sourceCatalog").ValueKind.Should().Be(JsonValueKind.Array);
        data.GetProperty("itemId").GetGuid().Should().Be(itemId);
        data.GetProperty("versionId").GetGuid().Should().Be(versionId);
        data.GetProperty("contentHash").GetString().Should().Be(version.GetProperty("contentHash").GetString());
    }

    private async Task<string> ProposeAsync(HttpClient client)
    {
        var (version, packageKey) = await SaveVersionAsync(client);

        var proposed = await CallToolAsync(client, "honua_studio_propose_publication",
            $$"""{"itemId":"{{version.GetProperty("itemId").GetGuid():D}}","versionId":"{{version.GetProperty("versionId").GetGuid():D}}","contentHash":"{{version.GetProperty("contentHash").GetString()}}","route":"/studio/{{packageKey}}","visibility":"personal"}""");
        proposed.GetProperty("status").GetString().Should().Be("AwaitingApproval");
        var proposalId = proposed.GetProperty("proposalId").GetString();
        proposalId.Should().NotBeNullOrWhiteSpace();
        return proposalId!;
    }

    private async Task<(JsonElement Version, string PackageKey)> SaveVersionAsync(HttpClient client)
    {
        var packageKey = $"self-approval-{Guid.NewGuid():N}";
        var created = await CallToolAsync(client, "honua_studio_create_draft",
            $$"""{"packageKey":"{{packageKey}}","family":"dashboard","schemaVersion":"1.0"}""");
        var draftId = created.GetProperty("draftId").GetGuid();

        var updated = await CallToolAsync(client, "honua_studio_update_draft",
            $$$"""{"body":{"layers":[{"id":"roads"}],"view":{"center":[-158,22],"zoom":7}},"draftId":"{{{draftId:D}}}","generation":1,"packageKey":"{{{packageKey}}}","schemaVersion":"1.0"}""");
        var generation = updated.GetProperty("generation").GetInt64();

        await CallToolAsync(client, "honua_studio_validate_draft", $$"""{"draftId":"{{draftId:D}}"}""");

        var saved = await CallToolAsync(client, "honua_studio_save_version",
            $$"""{"draftId":"{{draftId:D}}","generation":{{generation}}}""");
        return (saved.GetProperty("version"), packageKey);
    }

    private static async Task<JsonElement> GetProposalAsync(HttpClient client, string proposalId)
    {
        using var response = await client.GetAsync($"/api/v1/admin/proposals/{proposalId}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private HttpClient CreateBearerClient(string token)
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<JsonElement> CallToolAsync(HttpClient client, string toolName, string argumentsJson)
    {
        var response = await ApprovedStudioDraftCall.RpcAsync(
            client,
            $$$"""{"jsonrpc":"2.0","id":"{{{toolName}}}","method":"tools/call","params":{"name":"{{{toolName}}}","arguments":{{{argumentsJson}}}}}""");
        var completed = await ApprovedStudioDraftCall.CompleteAsync(response, toolName, (_fixture, _identityProvider, Tenant, null));
        if (completed is { } value) return value;
        return ApprovedStudioDraftCall.ReadResult(response, toolName);
    }

    private static string CreateToken(string subject, bool administrator = false)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256);
        List<Claim> claims =
        [
            new Claim("sub", subject),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim("tid", Tenant),
            new Claim("scope", OperatorScopeCatalog.Full),
        ];
        if (administrator)
        {
            claims.Add(new Claim("roles", "admin"));
        }

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("throw")]
    [InlineData("nonpersisted")]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_DenialAuditUnavailable_ReturnsSafe503WithoutResolving(string mode)
    {
        const string subject = "studio-proposer-audit-outage";
        using var proposer = CreateBearerClient(CreateToken(subject));
        using var approver = CreateBearerClient(CreateToken(subject, administrator: true));
        var proposalId = await ProposeAsync(proposer);
        _denialAuditMode = mode;
        using var response = await approver.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", null);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
        body.Should().NotContain("FAKE_AUDIT_SINK_SECRET_CANARY");
        (await GetProposalAsync(approver, proposalId)).GetProperty("status").GetString()
            .Should().Be("AwaitingApproval");
        using var scope = _fixture.Services.CreateScope();
        var audits = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { ResourceId = proposalId, PageSize = 20 });
        audits.Items.Should().NotContain(item => item.Action == "operation.approval_denied");
    }

    [IntegrationTest]
    [Operation(Operations.ApprovalManagement)]
    [Endpoint("POST /api/v1/admin/proposals/{id}/approve")]
    public async Task ApproveProposal_MissingOrPermissionDenied_DoesNotCreateProposalAuditJoin()
    {
        using var proposer = CreateBearerClient(CreateToken("studio-no-approval-permission"));
        using var administrator = CreateBearerClient(CreateToken("studio-audit-reader", administrator: true));
        var proposalId = await ProposeAsync(proposer);
        using var forbidden = await proposer.PostAsync($"/api/v1/admin/proposals/{proposalId}/approve", null);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var missingId = Guid.NewGuid().ToString("N");
        using var missing = await administrator.PostAsync($"/api/v1/admin/proposals/{missingId}/approve", null);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var scope = _fixture.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IAuditLogReader>();
        foreach (var id in new[] { proposalId, missingId })
        {
            var audits = await reader.ListAsync(new AuditLogFilter { ResourceId = id, PageSize = 20 });
            audits.Items.Should().NotContain(item => item.Action == "operation.approval_denied");
        }
    }

    private sealed class DenialAuditSwitch(IAuditLog inner, Func<string> mode) : IAuditLog
    {
        public bool IsPersisted => mode() != "nonpersisted" && inner.IsPersisted;
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (auditEvent.Action != "operation.approval_denied") return inner.RecordAsync(auditEvent, cancellationToken);
            if (mode() == "throw") throw new InvalidOperationException("FAKE_AUDIT_SINK_SECRET_CANARY");
            return mode() == "null" ? Task.FromResult<string?>(null) : inner.RecordAsync(auditEvent, cancellationToken);
        }
    }

    private sealed class AllowAllOperatorAuthorizationEvaluator : IOperatorAuthorizationEvaluator
    {
        public Task<AccessDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            OperatorAuthorizationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessDecision.Allowed("self-approval fixture"));
    }
}
