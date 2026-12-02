// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

/// <summary>Unit tests for Mcp:Enabled, Mcp:RequireAuthForDiscovery, and hardened Production defaults.</summary>
[Protocol(TestProtocols.Mcp)]
[Operation(Operations.GetMetadata)]
public sealed class McpSurfaceSwitchesUnitTests
{
    [UnitTest]
    public void McpOptions_DefaultsAndIsEnabledConfigHelper_HonorExplicitSwitch()
    {
        var defaults = new McpOptions();
        defaults.Enabled.Should().BeTrue();
        defaults.RequireAuthForDiscovery.Should().BeFalse();

        McpOptions.IsEnabled(BuildConfig()).Should().BeTrue();
        McpOptions.IsEnabled(BuildConfig(("Mcp:Enabled", "true"))).Should().BeTrue();
        McpOptions.IsEnabled(BuildConfig(("Mcp:Enabled", "false"))).Should().BeFalse();
    }

    [UnitTest]
    public void MapMcpDataAccessSurface_WhenDisabled_RegistersNoRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Options.Create(new McpOptions { Enabled = false }));
        builder.Services.AddSingleton(Options.Create(BuildOidcOptions()));
        var app = builder.Build();

        app.MapMcpDataAccessSurface();

        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        dataSource.Endpoints.Should().BeEmpty("Mcp:Enabled=false must skip all /mcp and metadata routes");
    }

    [UnitTest]
    public async Task RequireDiscoveryAuthentication_WhenEnabled_RejectsAnonymousAndAllowsAuthenticated()
    {
        var anonymousContext = CreateFilterContext(new McpOptions { RequireAuthForDiscovery = true });
        var nextCalled = false;
        var denied = await McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync(
            anonymousContext,
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeFalse();
        var result = denied.Should().BeAssignableTo<IResult>().Subject;
        await result.ExecuteAsync(anonymousContext.HttpContext);
        anonymousContext.HttpContext.Response.StatusCode.Should().Be((int)HttpStatusCode.Unauthorized);

        var authContext = CreateFilterContext(new McpOptions { RequireAuthForDiscovery = true });
        authContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("sub", "op-1")], OidcAuthenticationExtensions.JwtBearerScheme));
        var allowed = await McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync(
            authContext,
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeTrue();
        allowed.Should().NotBeNull();
    }

    [UnitTest]
    public async Task RequireDiscoveryAuthentication_WhenDisabled_AllowsAnonymous()
    {
        var context = CreateFilterContext(new McpOptions { RequireAuthForDiscovery = false });
        var nextCalled = false;
        _ = await McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync(
            context,
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeTrue();
    }

    [UnitTest]
    public void ProductionSettings_DefaultMcpDisabledAndDiscoveryAuthRequired()
    {
        var root = FindRepoRoot();
        var prodPath = Path.Join(root, "src", "Honua.Server", "appsettings.Production.json");
        using var document = JsonDocument.Parse(File.ReadAllText(prodPath));
        var mcp = document.RootElement.GetProperty("Mcp");

        mcp.GetProperty("Enabled").GetBoolean().Should().BeFalse();
        mcp.GetProperty("RequireAuthForDiscovery").GetBoolean().Should().BeTrue();
    }

    private static IConfiguration BuildConfig(params (string Key, string? Value)[] entries)
    {
        var data = entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static OidcAuthenticationOptions BuildOidcOptions() => new()
    {
        Enabled = true,
        Generic = new GenericOidcProviderOptions
        {
            Enabled = true,
            Authority = "https://auth.example.com",
            ClientId = "https://mcp.example.com/mcp"
        }
    };

    private static DefaultEndpointFilterInvocationContext CreateFilterContext(McpOptions options)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(options))
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Response.Body = new MemoryStream();
        return new DefaultEndpointFilterInvocationContext(httpContext);
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Join(current.FullName, "Honua.sln")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate Honua.sln from test base directory.");
    }
}
