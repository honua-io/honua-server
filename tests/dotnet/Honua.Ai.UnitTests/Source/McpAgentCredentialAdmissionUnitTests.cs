// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.UnitTests.Source;

[Protocol(TestProtocols.Mcp)]
[Operation(Operations.Security)]
public sealed class McpAgentCredentialAdmissionUnitTests
{
    [UnitTest]
    public void IsAdmitted_DefaultsOffAndAllowsAnonymousWhenEnabled()
    {
        var defaultOptions = CreateContextAllowingAnyCredential(CreatePersonPrincipal());
        var anonymous = CreateContextRequiringAgentCredential(new ClaimsPrincipal(new ClaimsIdentity()));

        McpAgentCredentialAdmission.IsAdmitted(defaultOptions).Should().BeTrue();
        McpAgentCredentialAdmission.IsAdmitted(anonymous).Should().BeTrue();
    }

    [UnitTest]
    public void IsAdmitted_WhenEnabled_RefusesPersonCredentialEvenAfterRouteStamping()
    {
        var context = CreateContextRequiringAgentCredential(CreatePersonPrincipal());
        context.Request.Path = McpEndpointExtensions.RoutePath;
        context.Request.Headers.Authorization = "Bearer person-token";

        // Middleware stamps a synthetic agent role and records the bearer before endpoint filters run.
        AgentPrincipal.MarkRequestPrincipal(context);

        AgentPrincipal.IsAgent(context).Should().BeTrue();
        AgentPrincipal.IsAgentCredential(context).Should().BeFalse();
        McpAgentCredentialAdmission.IsAdmitted(context).Should().BeFalse();
    }

    [UnitTest]
    public void IsAdmitted_WhenEnabled_AdmitsAgentGrantBindingAndRole()
    {
        var agentKey = CreateContextRequiringAgentCredential(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(AdminApiKeyPermission.PermissionClaimType, AgentPrincipal.AgentGrant)],
                authenticationType: "ApiKey")));
        var mcpAudience = CreateContextRequiringAgentCredential(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("aud", "honua-mcp")],
                authenticationType: "Bearer")));
        var configuredClient = CreateContextRequiringAgentCredential(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("azp", "agent-cli")],
                authenticationType: "Bearer")),
            new OidcAuthenticationOptions { AgentClientIds = ["agent-cli"] });
        var agentRole = CreateContextRequiringAgentCredential(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "agent")],
                authenticationType: "Bearer")));

        McpAgentCredentialAdmission.IsAdmitted(agentKey).Should().BeTrue();
        McpAgentCredentialAdmission.IsAdmitted(mcpAudience).Should().BeTrue();
        McpAgentCredentialAdmission.IsAdmitted(configuredClient).Should().BeTrue();
        McpAgentCredentialAdmission.IsAdmitted(agentRole).Should().BeTrue();
    }

    [UnitTest]
    public async Task RequireAgentCredentialAsync_RefusesPersonWithForbiddenJsonRpcError()
    {
        var httpContext = CreateContextRequiringAgentCredential(CreatePersonPrincipal());
        httpContext.Response.Body = new MemoryStream();
        var nextCalled = false;
        var filterContext = new DefaultEndpointFilterInvocationContext(httpContext);

        var result = await McpAgentCredentialAdmission.RequireAgentCredentialAsync(
            filterContext,
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeFalse();
        result.Should().BeAssignableTo<IResult>();
        await ((IResult)result!).ExecuteAsync(httpContext);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        httpContext.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(httpContext.Response.Body);
        document.RootElement.GetProperty("error").GetProperty("message").GetString()
            .Should().Be(McpAgentCredentialAdmission.RefusalMessage);
    }

    [UnitTest]
    public void RequireAgentCredentialAsync_IsAdmitted_IgnoresUnstampedUserSuppliedMarker()
    {
        // A non-framework claim with the route-stamped name must not hide a real agent role.
        var spoofed = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, "agent"),
            new Claim(AgentPrincipal.RouteStampedAgentClaimType, bool.TrueString),
        ],
            authenticationType: "Bearer"));
        var context = CreateContextRequiringAgentCredential(spoofed);

        AgentPrincipal.IsAgentCredential(context).Should().BeTrue();
    }

    private static ClaimsPrincipal CreatePersonPrincipal()
        => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-1"),
            new Claim(ClaimTypes.Role, "viewer"),
        ],
            authenticationType: "Bearer"));

    private static DefaultHttpContext CreateContextAllowingAnyCredential(ClaimsPrincipal user)
        => CreateContextCore(user, new McpOptions { RequireAgentCredential = false }, oidcOptions: null);

    private static DefaultHttpContext CreateContextRequiringAgentCredential(
        ClaimsPrincipal user,
        OidcAuthenticationOptions? oidcOptions = null)
        => CreateContextCore(user, new McpOptions { RequireAgentCredential = true }, oidcOptions);

    private static DefaultHttpContext CreateContextCore(
        ClaimsPrincipal user,
        McpOptions mcpOptions,
        OidcAuthenticationOptions? oidcOptions)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<McpAgentTokenRegistry>();
        services.AddSingleton(Options.Create(mcpOptions));
        if (oidcOptions is not null)
        {
            services.AddSingleton(Options.Create(oidcOptions));
        }

        return new DefaultHttpContext
        {
            User = user,
            RequestServices = services.BuildServiceProvider(),
        };
    }
}
