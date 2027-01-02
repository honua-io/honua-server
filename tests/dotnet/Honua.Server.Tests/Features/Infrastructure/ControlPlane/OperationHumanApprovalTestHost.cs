// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

internal sealed class OperationHumanApprovalTestHost : IDisposable
{
    private readonly TestRequestContextAccessor _requests = new();
    private readonly ServiceProvider _services;

    public OperationHumanApprovalTestHost(
        IDataProtectionProvider? protection = null,
        ISecurityTokenStore? sharedSessions = null,
        OperationHumanApprovalTestOptions? options = null)
    {
        options ??= new OperationHumanApprovalTestOptions();
        Clock = new ApprovalTestClock();
        Permissions = Substitute.For<IPermissionResolver>();
        Permissions.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<AuthorizationOperation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(PermissionDecision.NoMatch());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        var configValues = new Dictionary<string, string?> { ["Public:BaseUrl"] = options.Audience };
        if (options.AllowSelfApproval.HasValue)
        {
            configValues["Operations:Approval:AllowSelfApproval"] = options.AllowSelfApproval.Value.ToString();
        }

        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configValues).Build());
        services.AddSingleton<IHttpContextAccessor>(_requests);
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IDataProtectionProvider>(protection ?? new EphemeralDataProtectionProvider());
        services.AddSingleton(Permissions);
        services.AddSingleton<AdminAuthSessionStore>();
        services.AddSingleton<IClaimsTransformation>(new ManagedMembershipClaimsTransformation(options.Memberships));
        services.AddScoped<RequestTenantContext>();
        services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<RequestTenantContext>());
        services.AddAuthorization(options => options.AddPolicy(
            AuthenticationExtensions.AdminApprovePolicy, policy => policy.RequireRole("admin")));
        services.AddSingleton(sharedSessions ?? new InMemorySecurityTokenStore());
        ConfigureReplayStore(services, options);
        services.AddSingleton<OperationHumanApprovalAuthority>();
        services.AddScoped<IAuditLog>(_ => AuditLog);
        services.AddSingleton<IAdminApiKeyStore>(ApiKeys);
        _services = services.BuildServiceProvider();
    }

    private static void ConfigureReplayStore(ServiceCollection services, OperationHumanApprovalTestOptions options)
    {
        if (!options.RegisterReplayStore) return;
        services.AddSingleton<ITokenReplayStore>(provider =>
            options.ReplayStore ?? new InMemoryTokenReplayStore(provider.GetRequiredService<TimeProvider>()));
    }

    public ApprovalTestClock Clock { get; }
    public RecordingApprovalAuditLog AuditLog { get; } = new();
    public InMemoryAdminApiKeyStore ApiKeys { get; } = new();
    public IPermissionResolver Permissions { get; }
    public HttpContext Context => _requests.HttpContext!;
    public OperationHumanApprovalAuthority Authority => _services.GetRequiredService<OperationHumanApprovalAuthority>();
    public AdminAuthSessionStore Sessions => _services.GetRequiredService<AdminAuthSessionStore>();

    public async Task<ApprovalTestHuman> CreateHumanAsync(
        string subject = "person", AdminAuthSessionOrigin origin = AdminAuthSessionOrigin.InteractiveOidc)
    {
        AdminAuthSessionClaim[] claims = origin == AdminAuthSessionOrigin.Builtin
            ? [new() { Type = ClaimTypes.NameIdentifier, Value = subject },
               new() { Type = ClaimTypes.Name, Value = "admin" },
               new() { Type = ClaimTypes.Role, Value = "admin" }]
            :
        [
            new() { Type = "sub", Value = subject },
            new() { Type = "iss", Value = "https://idp.example.com" },
            new() { Type = ClaimTypes.Role, Value = "admin" },
            new() { Type = "amr", Value = "pwd" },
            new() { Type = "sid", Value = "claimed-interactive-session" },
        ];
        var id = await Sessions.CreateAuthenticatedSessionAsync(
            new AdminAuthAuthenticatedSession
            {
                ProviderKey = origin == AdminAuthSessionOrigin.Builtin ? "builtin" : "oidc",
                AccessToken = origin == AdminAuthSessionOrigin.Builtin ? string.Empty : "access-token",
                IdToken = origin == AdminAuthSessionOrigin.Builtin ? null : "id-token",
                Claims = claims,
                ExpiresAt = Clock.GetUtcNow().AddMinutes(30),
                Origin = origin
            }, CancellationToken.None);
        return new ApprovalTestHuman(id, AdminAuthClaimsProjector.CreatePrincipal(
            claims, OidcAuthenticationExtensions.AdminSessionScheme,
            origin == AdminAuthSessionOrigin.Builtin ? "admin" : "oidc"));
    }

    // The requester id of a change made with a new agent key that was issued to these people.
    public async Task<string> IssueKeyAsync(params ApprovalTestHuman[] people)
    {
        var key = await ApiKeys.CreateAsync(
            "agent",
            ["admin:read", AgentPrincipal.AgentGrant],
            expiresAt: null,
            new AdminApiKeyIssuer("Person", [.. people.Select(static person => person.ActorId)]),
            restrictions: null,
            CancellationToken.None);
        return KeyActorId(key.Record.Id);
    }

    public static string KeyActorId(Guid keyId) => $"ApiKey:api-key:{keyId:D}";

    public void ReviewRequest(ApprovalTestHuman human) => SetRequest(human, AdminHumanApprovalEndpointMetadata.Review);

    public void ApproveRequest(ApprovalTestHuman human, OperationHumanApprovalReview review)
    {
        SetRequest(human, AdminHumanApprovalEndpointMetadata.Approve);
        Context.Request.Headers[OperationHumanApprovalAuthority.CapabilityHeader] = review.Capability;
    }

    public void GateReviewRequest(ApprovalTestHuman human, WorkflowOperationRecord operation)
    {
        SetRequest(human, AdminHumanApprovalEndpointMetadata.Review);
        _services.GetRequiredService<RequestTenantContext>().Set(operation.Audit.TenantId, TenantContextSource.Claim);
        var gate = operation.CoordinatedRelease!.CurrentStep == CoordinatedReleaseStep.ContainerRollout ? "container" : "data";
        Context.Request.Path = $"/api/v1/admin/metadata/coordinated-releases/operations/{operation.OperationId}/approval-review/{gate}";
    }

    public void GateApproveRequest(ApprovalTestHuman human, WorkflowOperationRecord operation, CoordinatedReleaseHumanReview review)
    {
        SetRequest(human, AdminHumanApprovalEndpointMetadata.Approve);
        _services.GetRequiredService<RequestTenantContext>().Set(operation.Audit.TenantId, TenantContextSource.Claim);
        var gate = operation.CoordinatedRelease!.CurrentStep == CoordinatedReleaseStep.ContainerRollout ? "container" : "data";
        Context.Request.Path = $"/api/v1/admin/metadata/coordinated-releases/operations/{operation.OperationId}/approve/{gate}";
        Context.Request.Headers[OperationHumanApprovalAuthority.CapabilityHeader] = review.Capability;
    }

    public void DeployReviewRequest(ApprovalTestHuman human, WorkflowOperationRecord operation, string action)
    {
        SetRequest(human, AdminHumanApprovalEndpointMetadata.Review);
        _services.GetRequiredService<RequestTenantContext>().Set(operation.Audit.TenantId, TenantContextSource.Claim);
        Context.Request.Path = $"/api/v1/admin/deploy/operations/{operation.OperationId}/approval-review/{action}";
    }

    public void DeployApproveRequest(ApprovalTestHuman human, WorkflowOperationRecord operation,
        string action, OperationHumanApprovalReview review)
    {
        SetRequest(human, AdminHumanApprovalEndpointMetadata.Approve);
        _services.GetRequiredService<RequestTenantContext>().Set(operation.Audit.TenantId, TenantContextSource.Claim);
        Context.Request.Path = $"/api/v1/admin/deploy/operations/{operation.OperationId}/{action}";
        Context.Request.Headers[OperationHumanApprovalAuthority.CapabilityHeader] = review.Capability;
    }

    public static OperationProposalApprovalContext Approval(ApprovalTestHuman human) => new()
    {
        ApprovedBy = CanonicalSecurityActor.Resolve(human.Principal)!.ActorId,
        TenantId = "tenant-a",
    };

    public static OperationProposal Proposal(string requester = "agent:requester")
    {
        var plan = new OperationProposalPlan { Summary = "Change a setting", ExecutionPayload = "{}" };
        var policy = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.AdminConfigChange,
            HonuaEdition.Community, "agent-approval-floor");
        var planHash = OperationApprovalPlanSeal.Compute(plan);
        return new OperationProposal
        {
            ProposalId = "proposal-a",
            TenantId = "tenant-a",
            OperationId = LegacyOperationIds.For(OperationClass.AdminConfigChange),
            Kind = OperationClass.AdminConfigChange,
            RequestedBy = requester,
            Status = OperationProposalStatus.AwaitingApproval,
            Version = 3,
            Plan = plan,
            SealedPlanHash = planHash,
            GuardrailDecision = policy,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Initiation = new OperationInitiationEvidence
            {
                Version = OperationInitiationEvidence.CurrentVersion,
                Kind = OperationInitiationKind.Agent,
                Channel = OperationInitiationChannel.NoninteractiveHttp,
                PrincipalId = requester,
                TenantId = "tenant-a",
                PlanHash = planHash,
                PolicyRevision = OperationGateway.ComputePolicyRevision(policy),
                AcceptedAt = DateTimeOffset.UtcNow,
            },
        };
    }

    private void SetRequest(ApprovalTestHuman human, AdminHumanApprovalEndpointMetadata metadata)
    {
        var context = new DefaultHttpContext { RequestServices = _services, User = human.Principal };
        context.Request.Method = metadata == AdminHumanApprovalEndpointMetadata.Review ? "GET" : "POST";
        context.Request.Path = "/api/v1/admin/proposals/proposal-a/" +
            (metadata == AdminHumanApprovalEndpointMetadata.Review ? "approval-review" : "approve");
        context.Request.Headers.Cookie = AdminAuthSessionStore.AuthSessionCookieName + "=" + human.SessionId;
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "human approval"));
        _services.GetRequiredService<RequestTenantContext>().Set("tenant-a", TenantContextSource.Claim);
        _requests.HttpContext = context;
    }

    public void Dispose() => _services.Dispose();

    private sealed class TestRequestContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}

internal sealed class ApprovalTestHuman(string sessionId, ClaimsPrincipal principal)
{
    public string SessionId { get; } = sessionId;
    public ClaimsPrincipal Principal { get; } = principal;
    public string ActorId => CanonicalSecurityActor.Resolve(Principal)!.ActorId;
}

internal sealed class ApprovalTestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan elapsed) => _now += elapsed;
}

internal sealed record OperationHumanApprovalTestOptions
{
    public string Audience { get; init; } = "https://server.example.com";
    public IPrincipalMembershipSource? Memberships { get; init; }
    public bool? AllowSelfApproval { get; init; }
    public bool RegisterReplayStore { get; init; } = true;
    public ITokenReplayStore? ReplayStore { get; init; }
}

internal sealed class RecordingApprovalAuditLog : IAuditLog
{
    public List<AuditEvent> Events { get; } = [];

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        Events.Add(auditEvent);
        return Task.FromResult<string?>("receipt");
    }

    public AuditEvent ShouldHaveRecordedDenial(string workflowId, string reason)
    {
        var denial = Events.Should().ContainSingle(audit => audit.Action == "operation.approval_denied").Which;
        denial.ResourceId.Should().Be(workflowId);
        denial.Outcome.Should().Be(AuditOutcome.Denied);
        using var details = JsonDocument.Parse(denial.Details!);
        details.RootElement.GetProperty("reason").GetString().Should().Be(reason);
        return denial;
    }
}
