// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests;

internal enum AdminTestCallerScope
{
    PlatformAdmin,
    TenantBoundAdmin,
}

internal static class AdminEndpointTestHost
{
    private const string PlatformAdminRole = "admin";
    private const string TenantClaimType = "tenant_id";

    public static async Task<IHost> StartAsync(
        AdminTestCallerScope callerScope,
        Action<IServiceCollection> configureServices,
        Action<IEndpointRouteBuilder> mapEndpoints)
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webHost => webHost
                .UseTestServer()
                .ConfigureServices(services => ConfigureServices(services, configureServices))
                .Configure(app => ConfigurePipeline(app, callerScope, mapEndpoints)))
            .Build();

        await host.StartAsync();
        return host;
    }

    private static void ConfigureServices(IServiceCollection services, Action<IServiceCollection> configureServices)
    {
        services.AddRouting();
        services.AddLogging();
        services.AddApiVersioning();
        services.AddHttpContextAccessor();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, AdminPermissionAuthorizationHandler>();
        services.AddAuthorization(options =>
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireRole(PlatformAdminRole, AdminApiKeyPermission.ApprovedOperationRole, AdminApiKeyPermission.ScopedAdminRole);
                policy.AddRequirements(new AdminPermissionRequirement());
            }));
        services.AddSingleton<IOptions<TenantContextOptions>>(
            Options.Create(new TenantContextOptions { Enabled = true }));
        configureServices(services);
    }

    private static void ConfigurePipeline(
        IApplicationBuilder app,
        AdminTestCallerScope callerScope,
        Action<IEndpointRouteBuilder> mapEndpoints)
    {
        app.Use(async (context, next) =>
        {
            context.User = CreatePrincipal(callerScope);
            await next().ConfigureAwait(false);
        });
        app.UseRouting();
        app.UseAuthorization();
        app.UseEndpoints(mapEndpoints);
    }

    private static ClaimsPrincipal CreatePrincipal(AdminTestCallerScope callerScope)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, callerScope == AdminTestCallerScope.TenantBoundAdmin ? "tenant-admin-1" : "platform-admin-1"),
            new(ClaimTypes.Role, PlatformAdminRole),
        };
        if (callerScope == AdminTestCallerScope.TenantBoundAdmin)
        {
            claims.Add(new Claim(TenantClaimType, "tenant-a"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }
}
