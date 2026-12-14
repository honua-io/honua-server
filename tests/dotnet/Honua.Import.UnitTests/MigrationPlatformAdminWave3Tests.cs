// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Asp.Versioning;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Import.UnitTests;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class MigrationPlatformAdminWave3Tests
{
    [UnitTest]
    public async Task MigrationPerformanceEvidenceAndScannerEndpoints_MultiTenantMode_DenyTenantAdminAndAllowPlatformAdmin()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning(options => options.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.Configure<TenantContextOptions>(options => options.Enabled = true);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireRole("admin"));
        });

        await using var app = builder.Build();
        app.MapMigrationPerformanceEvidenceEndpoints();
        app.MapMigrationScannerEndpoints();

        var expectedRouteNames = new[]
        {
            "GetLatestMigrationPerformanceEvidence",
            "ListMigrationPerformanceEvidenceHistory",
            "GetMigrationPerformanceEvidenceById",
            "ScanMigrationSource",
        };

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        var tenantAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "tenant-a-admin"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tid", "tenant-a"),
        ], "TestAuth"));

        var platformAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "platform-admin"),
            new Claim(ClaimTypes.Role, "admin"),
        ], "TestAuth"));

        var authService = app.Services.GetRequiredService<IAuthorizationService>();
        var policyProvider = app.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var routeName in expectedRouteNames)
        {
            var endpoint = endpoints.FirstOrDefault(e =>
                string.Equals(e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName, routeName, StringComparison.Ordinal));
            endpoint.Should().NotBeNull($"route '{routeName}' must be registered");

            var authorizeData = endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var inlinePolicies = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();
            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, inlinePolicies);
            policy.Should().NotBeNull($"route '{routeName}' must declare authorization policies");

            var tenantContext = new DefaultHttpContext
            {
                RequestServices = app.Services,
                User = tenantAdmin,
            };
            var tenantResult = await authService.AuthorizeAsync(tenantAdmin, tenantContext, policy!);
            tenantResult.Succeeded.Should().BeFalse($"tenant-bound admin must be denied on '{routeName}'");

            var platformContext = new DefaultHttpContext
            {
                RequestServices = app.Services,
                User = platformAdmin,
            };
            var platformResult = await authService.AuthorizeAsync(platformAdmin, platformContext, policy!);
            platformResult.Succeeded.Should().BeTrue($"platform admin must remain allowed on '{routeName}'");
        }
    }
}
