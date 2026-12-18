// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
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

    private static ClaimsPrincipal Authenticated()
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "ApiKey"));
}
