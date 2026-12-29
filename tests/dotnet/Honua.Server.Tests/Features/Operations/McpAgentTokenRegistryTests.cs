// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Middleware;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.OperationLineage;

public sealed class McpAgentTokenRegistryTests
{
    [UnitTest]
    [SecurityTest]
    public void McpAgentTokenRegistry_CrossTransportReplayAndUnauthenticatedRejection_WorkAsExpected()
    {
        var tokenRegistry = new McpAgentTokenRegistry();
        const string recordedToken = "mcp-recorded-bearer-token";
        const string unauthenticatedToken = "forged-unauthenticated-token";

        // Unauthenticated /mcp requests must never pollute or populate the registry.
        using var anonymousServices = new ServiceCollection().AddSingleton(tokenRegistry).BuildServiceProvider();
        var anonymousMcp = new DefaultHttpContext { RequestServices = anonymousServices };
        anonymousMcp.Request.Path = "/mcp";
        anonymousMcp.Request.Headers["X-API-Key"] = unauthenticatedToken;
        AgentPrincipal.MarkRequestPrincipal(anonymousMcp);
        tokenRegistry.IsRecordedToken(unauthenticatedToken).Should().BeFalse();

        // Recorded MCP token must be detected across GeoServices authorization header, X-Honua-Token, and ?token=.
        tokenRegistry.RecordToken(recordedToken);
        using var services = new ServiceCollection().AddSingleton(tokenRegistry).BuildServiceProvider();

        var geoServicesHeader = new DefaultHttpContext { RequestServices = services, User = Authenticated() };
        geoServicesHeader.Request.Headers[PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader] = $"Bearer {recordedToken}";
        AgentPrincipal.IsAgent(geoServicesHeader).Should().BeTrue();

        var honuaHeader = new DefaultHttpContext { RequestServices = services, User = Authenticated() };
        honuaHeader.Request.Headers["X-Honua-Token"] = recordedToken;
        AgentPrincipal.IsAgent(honuaHeader).Should().BeTrue();

        var queryReplay = new DefaultHttpContext { RequestServices = services, User = Authenticated() };
        queryReplay.Request.QueryString = new QueryString($"?token={recordedToken}");
        AgentPrincipal.IsAgent(queryReplay).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("X-API-Key: agent-key", "Authorization: ApiKey agent-key")]
    [InlineData("X-API-Key: agent-key", "Authorization: apikey  agent-key ")]
    [InlineData("X-API-Key: agent-key", "Authorization: Basic dXNlcjphZ2VudC1rZXk=")]
    [InlineData("Authorization: ApiKey agent-key", "X-API-Key: agent-key")]
    [InlineData("Authorization: ApiKey agent-key", "Authorization: Bearer agent-key")]
    public void IsRecordedRequest_SameCredentialOnAnotherTransport_IsRecognized(
        string recordedHeader, string presentedHeader)
    {
        var registry = new McpAgentTokenRegistry();
        registry.RecordAuthenticatedMcpRequest(WithHeader(recordedHeader));

        registry.IsRecordedRequest(WithHeader(presentedHeader)).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("ApiKey person-key")]
    [InlineData("ApiKey")]
    [InlineData("Basic dXNlcjpwZXJzb24ta2V5")]
    [InlineData("Basic not-base64")]
    public void IsRecordedRequest_DifferentOrMissingCredential_IsNotRecognized(string authorization)
    {
        var registry = new McpAgentTokenRegistry();
        registry.RecordAuthenticatedMcpRequest(WithHeader("X-API-Key: agent-key"));

        registry.IsRecordedRequest(WithHeader($"Authorization: {authorization}")).Should().BeFalse();
    }

    private static DefaultHttpContext WithHeader(string header)
    {
        var separator = header.IndexOf(": ", StringComparison.Ordinal);
        var context = new DefaultHttpContext { User = Authenticated() };
        context.Request.Headers[header[..separator]] = header[(separator + 2)..];
        return context;
    }

    [UnitTest]
    [SecurityTest]
    public void RequestScopedAgentOrigin_IsHonoredByPrincipalCallersEvenWhenUserPrincipalLacksAgentRole()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "oidc-admin-1"), new Claim(ClaimTypes.Role, "admin")],
                "OidcJwt")),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/v1/admin/api-keys";
        // Simulate JWT re-authentication replacing context.User after AgentOriginFeature was set.
        context.Features.Set(AgentOriginFeature.Instance);

        var httpAccessor = new HttpContextAccessor { HttpContext = context };
        using var services = new ServiceCollection()
            .AddSingleton<IHttpContextAccessor>(httpAccessor)
            .BuildServiceProvider();
        var evaluator = new DefaultOperatorApprovalEvaluator(
            Options.Create(new OperatorApprovalOptions { AdminExemptFromApproval = true, DestructiveActionsRequireApproval = false }),
            Options.Create(new RbacOptions()),
            NullLogger<DefaultOperatorApprovalEvaluator>.Instance,
            services);

        var destructiveRequirement = evaluator.Evaluate(context.User, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Delete,
            IsDestructive = true,
        });
        destructiveRequirement.IsRequired.Should().BeTrue("agent origin on HttpContext must defeat AdminExemptFromApproval");
        AdminApiKeyPermission.HasCredentialManagementAuthority(context).Should().BeFalse();
        AdminApiKeyKind.CallerOf(context).Should().Be(AdminApiKeyCaller.Agent);
        AuditContextResolver.ResolveAgent(context).Should().NotBeNullOrWhiteSpace();
        AgentPrincipal.EffectiveRoles(context).Should().Contain("agent");
    }

    [UnitTest]
    [SecurityTest]
    public void RecordToken_AtCapacity_EvictsLeastRecentlySeenInsteadOfSoonestExpiring()
    {
        var baseTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(baseTime);
        var registry = new McpAgentTokenRegistry(clock) { MaxEntries = 3 };

        var idleLongLived = CreateJwtWithLifetime(baseTime, TimeSpan.FromHours(24), "idle-long");
        var activeShortLived = CreateJwtWithLifetime(baseTime, TimeSpan.FromMinutes(5), "active-short");
        var otherLongLived = CreateJwtWithLifetime(baseTime, TimeSpan.FromHours(20), "other-long");
        var newestToken = CreateJwtWithLifetime(baseTime, TimeSpan.FromHours(12), "newest");

        registry.RecordToken(idleLongLived);
        registry.RecordToken(activeShortLived);
        registry.RecordToken(otherLongLived);

        registry.IsRecordedToken(activeShortLived).Should().BeTrue();
        registry.RecordToken(newestToken);

        registry.IsRecordedToken(idleLongLived).Should().BeFalse("least-recently-seen entry should be evicted first");
        registry.IsRecordedToken(activeShortLived).Should().BeTrue("recently active short-lived token must remain tracked");
        registry.IsRecordedToken(otherLongLived).Should().BeTrue();
        registry.IsRecordedToken(newestToken).Should().BeTrue();

        registry.RecordToken(activeShortLived);
        registry.IsRecordedToken(activeShortLived).Should().BeTrue("re-recording an active entry refreshes it without eviction");

        registry.Clear();
        registry.IsRecordedToken(activeShortLived).Should().BeFalse();
    }

    [UnitTest]
    [SecurityTest]
    public void RecordToken_ExpiredSweepAndZeroCapacity_BehaveSafely()
    {
        var baseTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(baseTime);
        var registry = new McpAgentTokenRegistry(clock) { MaxEntries = 2 };

        var expired = CreateJwtWithLifetime(baseTime, TimeSpan.FromMinutes(1), "exp");
        var live = CreateJwtWithLifetime(baseTime, TimeSpan.FromHours(1), "live");
        var fresh = CreateJwtWithLifetime(baseTime, TimeSpan.FromHours(1), "fresh");

        registry.RecordToken(expired);
        registry.RecordToken(live);
        clock.Advance(TimeSpan.FromMinutes(2));
        registry.RecordToken(fresh);

        registry.IsRecordedToken(expired).Should().BeFalse();
        registry.IsRecordedToken(live).Should().BeTrue("expired sweep frees capacity before evicting live entries");
        registry.IsRecordedToken(fresh).Should().BeTrue();

        var disabled = new McpAgentTokenRegistry(clock) { MaxEntries = 0 };
        disabled.RecordToken(fresh);
        disabled.IsRecordedToken(fresh).Should().BeFalse();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("Bearer\tmcp-tab-token", "mcp-tab-token")]
    [InlineData("  Bearer mcp-leading-space-token", "mcp-leading-space-token")]
    public void RecordAuthenticatedMcpRequest_NonCanonicalBearerWhitespace_RecordsAndDetectsReplay(
        string rawAuthorization,
        string expectedToken)
    {
        var registry = new McpAgentTokenRegistry();
        using var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();

        var mcpContext = new DefaultHttpContext { RequestServices = services, User = Authenticated() };
        mcpContext.Request.Path = "/mcp";
        mcpContext.Request.Headers.TryAdd("Authorization", rawAuthorization);
        registry.RecordAuthenticatedMcpRequest(mcpContext);

        registry.IsRecordedToken(expectedToken).Should().BeTrue();

        var replayContext = new DefaultHttpContext { RequestServices = services, User = Authenticated() };
        replayContext.Request.Headers.TryAdd("Authorization", rawAuthorization);
        registry.IsRecordedRequest(replayContext).Should().BeTrue();
    }

    [UnitTest]
    [SecurityTest]
    public void RecordAuthenticatedMcpRequest_UnvalidatedHonuaTokenAndQueryHeaders_DoNotEvictRealAgentTokens()
    {
        var registry = new McpAgentTokenRegistry { MaxEntries = 4 };
        registry.RecordToken("real-agent-1");
        registry.RecordToken("real-agent-2");
        registry.RecordToken("real-agent-3");

        var bearerContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "agent-4")],
                OidcAuthenticationExtensions.JwtBearerScheme)),
        };
        bearerContext.Request.Path = "/mcp";
        bearerContext.Request.Headers.Authorization = "Bearer real-agent-4";
        for (var i = 0; i < 25; i++)
        {
            bearerContext.Request.Headers.Append("X-Honua-Token", $"forged-honua-{i}");
        }

        bearerContext.Request.Headers["X-API-Key"] = "forged-api-key";
        bearerContext.Request.QueryString = new QueryString("?token=forged-q1&token=forged-q2");

        registry.RecordAuthenticatedMcpRequest(bearerContext);

        registry.IsRecordedToken("real-agent-1").Should().BeTrue();
        registry.IsRecordedToken("real-agent-2").Should().BeTrue();
        registry.IsRecordedToken("real-agent-3").Should().BeTrue();
        registry.IsRecordedToken("real-agent-4").Should().BeTrue();
        registry.IsRecordedToken("forged-honua-0").Should().BeFalse();
        registry.IsRecordedToken("forged-honua-24").Should().BeFalse();
        registry.IsRecordedToken("forged-api-key").Should().BeFalse();
        registry.IsRecordedToken("forged-q1").Should().BeFalse();

        // Cross-transport lookup on X-Honua-Token must still detect real recorded agent tokens.
        var replay = new DefaultHttpContext { User = Authenticated() };
        replay.Request.Headers["X-Honua-Token"] = "real-agent-4";
        registry.IsRecordedRequest(replay).Should().BeTrue();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData(OidcAuthenticationExtensions.AdminSessionScheme)]
    [InlineData(ClientCertificateAuthenticationDefaults.AuthenticationScheme)]
    public void RecordAuthenticatedMcpRequest_NonTokenAuthScheme_IgnoresUnvalidatedHeaderTokens(string scheme)
    {
        var registry = new McpAgentTokenRegistry { MaxEntries = 2 };
        registry.RecordToken("real-agent-1");
        registry.RecordToken("real-agent-2");

        var mcpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], scheme)),
        };
        mcpContext.Request.Path = "/mcp";
        mcpContext.Request.Headers.Append("X-Honua-Token", "junk-1");
        mcpContext.Request.Headers.Append("X-Honua-Token", "junk-2");
        mcpContext.Request.Headers["X-API-Key"] = "junk-api-key";
        mcpContext.Request.QueryString = new QueryString("?token=junk-query");

        registry.RecordAuthenticatedMcpRequest(mcpContext);

        registry.IsRecordedToken("real-agent-1").Should().BeTrue();
        registry.IsRecordedToken("real-agent-2").Should().BeTrue();
        registry.IsRecordedToken("junk-1").Should().BeFalse();
        registry.IsRecordedToken("junk-api-key").Should().BeFalse();
        registry.IsRecordedToken("junk-query").Should().BeFalse();
    }

    [UnitTest]
    [SecurityTest]
    public void RecordAuthenticatedMcpRequest_ApiKeySchemeWithDecoyBearer_RecordsApiKeyAndIgnoresDecoy()
    {
        var registry = new McpAgentTokenRegistry { MaxEntries = 2 };
        registry.RecordToken("existing-agent-1");

        var mcpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "agent-api-key")],
                AuthenticationExtensions.ApiKeyScheme)),
        };
        mcpContext.Request.Path = "/mcp";
        mcpContext.Request.Headers["X-API-Key"] = "real-agent-key";
        mcpContext.Request.Headers.Authorization = "Bearer decoy-bearer-token";

        registry.RecordAuthenticatedMcpRequest(mcpContext);

        registry.IsRecordedToken("existing-agent-1").Should().BeTrue();
        registry.IsRecordedToken("real-agent-key").Should().BeTrue();
        registry.IsRecordedToken("decoy-bearer-token").Should().BeFalse();

        var queryContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "agent-query-key")],
                AuthenticationExtensions.ApiKeyScheme)),
        };
        queryContext.Request.Path = "/mcp";
        queryContext.Request.QueryString = new QueryString("?token=query-agent-key");

        registry.RecordAuthenticatedMcpRequest(queryContext);

        registry.IsRecordedToken("query-agent-key").Should().BeTrue();
    }

    private static string CreateJwtWithLifetime(DateTimeOffset issuedAt, TimeSpan lifetime, string jti)
    {
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["jti"] = jti },
            NotBefore = issuedAt.UtcDateTime,
            Expires = (issuedAt + lifetime).UtcDateTime,
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(new byte[32]),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256),
        };
        return new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(descriptor);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static ClaimsPrincipal Authenticated()
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "ApiKey"));
}
