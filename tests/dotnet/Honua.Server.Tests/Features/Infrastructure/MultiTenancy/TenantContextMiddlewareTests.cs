// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

[Protocol(TestProtocols.TestQuality)]
public class TenantContextMiddlewareTests
{
    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /binding")]
    public async Task DefaultConfiguration_BearerWithoutTenantClaim_UsesPublicTenant()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("iss", "https://issuer.example"),
            authenticationType: "Bearer");

        var client = await CreateAppAsync(principal, useDefaultOptions: true);
        var response = await client.GetAsync("/binding");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public|public", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /binding")]
    public async Task SingleTenantConfiguration_IgnoresIdentityProviderTenantAndHeader()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "directory-tenant"),
            roles: ["platform_admin"],
            authenticationType: "Bearer");
        var client = await CreateAppAsync(principal, options => options.DefaultTenantId = "deployment",
            useDefaultOptions: true);
        client.DefaultRequestHeaders.Add(TenantContextOptions.TenantHeaderName, "other-tenant");

        var response = await client.GetAsync("/binding");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("deployment|deployment", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /binding")]
    public async Task SingleTenantConfiguration_BrowserPrincipal_UsesDeploymentBinding()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "directory-tenant"),
            authenticationType: "Cookies");
        var client = await CreateAppAsync(principal, useDefaultOptions: true);

        var response = await client.GetAsync("/binding");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public|public", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task ClaimBased_TidClaim_PopulatesTenantContextFromClaim()
    {
        var principal = AuthenticatedPrincipal(claims: ("tid", "tenant-a"));

        var client = await CreateAppAsync(principal: principal);
        var response = await client.GetAsync("/tenant");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Claim:tenant-a", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task ClaimBased_TidClaim_SetsActivityTenantTag()
    {
        var principal = AuthenticatedPrincipal(claims: ("tid", "tenant-trace-7"));
        var client = await CreateAppAsync(principal: principal);

        var response = await client.GetAsync("/tenant-activity");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("tenant-trace-7", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task ClaimBased_TenantIdClaim_PopulatesTenantContextWhenTidMissing()
    {
        var principal = AuthenticatedPrincipal(claims: ("tenant_id", "tenant-b"));

        var client = await CreateAppAsync(principal: principal);
        var response = await client.GetAsync("/tenant");

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Claim:tenant-b", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task ClaimBased_CustomConfiguredClaim_PopulatesEffectiveTenantContext()
    {
        var principal = AuthenticatedPrincipal(claims: ("organization_scope", "tenant-custom"));

        var client = await CreateAppAsync(
            principal,
            opt => opt.TenantClaimTypes = ["organization_scope"]);
        var response = await client.GetAsync("/tenant");

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Claim:tenant-custom", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task HeaderOverride_AcceptedWhenPrincipalHasMultiTenantAdminRole()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-home"),
            roles: ["multi_tenant_admin"]);

        var client = await CreateAppAsync(principal: principal);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");

        var response = await client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Header:tenant-target", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task HeaderOverride_RejectedWhenPrincipalLacksMultiTenantAdminRole()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-home"),
            roles: ["user"]);

        var client = await CreateAppAsync(principal: principal);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");

        var response = await client.SendAsync(request);

        // Header is ignored — falls back to the claim resolution.
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Claim:tenant-home", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task BearerHeaderOverride_WithoutMultiTenantRole_FailsClosed()
    {
        var principal = AuthenticatedPrincipal(
            claims:
            [
                ("tid", "tenant-home"),
                ("iss", "https://issuer-a.example"),
            ],
            roles: ["user"],
            authenticationType: "Bearer");
        var client = await CreateAppAsync(principal);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            "bearer:subject:https%3A%2F%2Fissuer-a.example:user-1",
            CanonicalSecurityActor.FindStampedValue(principal, CanonicalSecurityActor.CanonicalActorClaim));
        Assert.Null(CanonicalSecurityActor.FindStampedValue(
            principal,
            CanonicalSecurityActor.EffectiveTenantClaim));
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task HeaderOverride_MultiValuedHeader_ReturnsBadRequestInsteadOfFallingBack()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-home"),
            roles: ["multi_tenant_admin"]);

        var client = await CreateAppAsync(principal: principal);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-a");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-b");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_tenant_header", document.RootElement.GetProperty("code").GetString());
    }

    [IntegrationTheory]
    [InlineData("tenant-a,tenant-b")]
    [InlineData("tenant/escape")]
    [InlineData("   ")]
    [InlineData("0123456789abcdefg")]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task HeaderOverride_InvalidOrOversizedHeader_ReturnsBadRequestInsteadOfFallingBack(string invalidHeader)
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-home"),
            roles: ["multi_tenant_admin"]);

        var client = await CreateAppAsync(principal, options => options.MaxTenantIdLength = 16);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.TryAddWithoutValidation(TenantContextOptions.TenantHeaderName, invalidHeader);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_tenant_header", document.RootElement.GetProperty("code").GetString());
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task HeaderOverride_EmptyHeaderValue_ReturnsBadRequestInsteadOfFallingBack()
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddScoped<RequestTenantContext>()
            .AddScoped<ITenantContext>(sp => sp.GetRequiredService<RequestTenantContext>())
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Response.Body = new MemoryStream();
        context.Request.Path = "/tenant";
        context.User = AuthenticatedPrincipal(
            claims: ("tid", "tenant-home"),
            roles: ["multi_tenant_admin"]);
        // TestServer/HeaderDictionary.set_Item drops empty StringValues, so inject the raw
        // empty header dictionary directly to match an explicit `X-Honua-Tenant:` wire header.
        context.Features.Get<IHttpRequestFeature>()!.Headers = new HeaderDictionary(
            new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                [TenantContextOptions.TenantHeaderName] = new StringValues(""),
            });
        var nextCalled = false;
        var middleware = new TenantContextMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            Options.Create(new TenantContextOptions { Enabled = true, MaxTenantIdLength = 16 }),
            NullLogger<TenantContextMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("invalid_tenant_header", document.RootElement.GetProperty("code").GetString());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task BearerHeaderOverride_MultiValuedOrInvalidHeaderWithoutMultiTenantRole_FailsClosedWithForbidden()
    {
        var principal = AuthenticatedPrincipal(
            claims:
            [
                ("tid", "tenant-home"),
                ("iss", "https://issuer-a.example"),
            ],
            roles: ["user"],
            authenticationType: "Bearer");
        var client = await CreateAppAsync(principal);

        using var duplicateRequest = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        duplicateRequest.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-a");
        duplicateRequest.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-b");
        var duplicateResponse = await client.SendAsync(duplicateRequest);

        Assert.Equal(HttpStatusCode.Forbidden, duplicateResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await duplicateResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("permission_denied", doc.RootElement.GetProperty("code").GetString());
        }

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        invalidRequest.Headers.TryAddWithoutValidation(TenantContextOptions.TenantHeaderName, "tenant/bad");
        var invalidResponse = await client.SendAsync(invalidRequest);

        Assert.Equal(HttpStatusCode.Forbidden, invalidResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await invalidResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("permission_denied", doc.RootElement.GetProperty("code").GetString());
        }
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task BearerWithoutTenantClaim_FailsClosedBeforeAnonymousDefault()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "bearer-user"),
            authenticationType: "Federation");
        CanonicalSecurityActor.StampFrameworkClaim(
            (ClaimsIdentity)principal.Identity!,
            CanonicalSecurityActor.AuthenticationSchemeClaim,
            "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/tenant");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("authentication_required", document.RootElement.GetProperty("code").GetString());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/oidc/providers")]
    public async Task BearerWithoutTenantClaim_AdminControlPlaneContinuesWithNullTenant()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "bearer-admin"),
            roles: ["admin"],
            authenticationType: "Federation");
        CanonicalSecurityActor.StampFrameworkClaim(
            (ClaimsIdentity)principal.Identity!,
            CanonicalSecurityActor.AuthenticationSchemeClaim,
            "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/api/v1/admin/oidc/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Anonymous:<null>", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/oidc/providers")]
    public async Task BearerWithoutTenantClaim_VersionOnePointZeroAdminControlPlaneContinuesWithNullTenant()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "bearer-admin"),
            roles: ["admin"],
            authenticationType: "Federation");
        CanonicalSecurityActor.StampFrameworkClaim(
            (ClaimsIdentity)principal.Identity!,
            CanonicalSecurityActor.AuthenticationSchemeClaim,
            "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/api/v1.0/admin/oidc/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Anonymous:<null>", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task BearerWithoutTenantClaim_TenantBoundAdminMetadataIsRejected()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "bearer-admin"),
            roles: ["admin"],
            authenticationType: "Federation");
        CanonicalSecurityActor.StampFrameworkClaim(
            (ClaimsIdentity)principal.Identity!,
            CanonicalSecurityActor.AuthenticationSchemeClaim,
            "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/api/v1/admin/metadata/layers/7/fields");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("authentication_required", document.RootElement.GetProperty("code").GetString());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task OperatorBearerWithoutTenantClaim_TenantBoundRoute_ResolvesDefaultTenantLikeAdminSession()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal);
        var tenant = await client.GetStringAsync("/tenant");
        var binding = await client.GetStringAsync("/binding");

        Assert.Equal("Default:public", tenant);
        Assert.Equal("public|public", binding);
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("   ")]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task OperatorBearerWithoutTenantClaim_NoDefaultTenant_TenantBoundRouteIsRejected(string? defaultTenantId)
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal, options => options.DefaultTenantId = defaultTenantId);
        var response = await client.GetAsync("/tenant");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("authentication_required", document.RootElement.GetProperty("code").GetString());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task OperatorBearerWithTenantClaim_ClaimWinsOverDefaultTenant()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-a"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal);

        Assert.Equal("Claim:tenant-a", await client.GetStringAsync("/tenant"));
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task OperatorBearerWithUnauthorizedTenantHeader_IsDenied()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-other");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task JwtBearerWithoutTenantClaim_TenantBoundRouteIsRejected()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "external-user"),
            authenticationType: "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/tenant");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task OperatorBearerIdentityAlongsideJwtBearer_TenantBoundRouteIsRejected()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");
        principal.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Name, "external-user")], "Bearer"));

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/tenant");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/oidc/providers")]
    public async Task OperatorBearerWithoutTenantClaim_ExplicitControlPlaneRouteUsesDefaultTenant()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/api/v1/admin/oidc/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Default:public", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/oidc/providers")]
    public async Task OperatorBearerWithoutTenantClaim_NoDefaultTenant_ExplicitControlPlaneRouteContinues()
    {
        var principal = AuthenticatedPrincipal(
            claims: (ClaimTypes.Name, "operator"),
            authenticationType: "OperatorBearer");

        var client = await CreateAppAsync(principal, options => options.DefaultTenantId = null);
        var response = await client.GetAsync("/api/v1/admin/oidc/providers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Anonymous:<null>", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /binding")]
    public async Task BearerWithTenantResolutionDisabled_StampsIssuerQualifiedActor()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("iss", "https://issuer.example"),
            authenticationType: "Bearer");

        var client = await CreateAppAsync(principal, options => options.Enabled = false);
        var response = await client.GetAsync("/binding");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "bearer:subject:https%3A%2F%2Fissuer.example:user-1",
            CanonicalSecurityActor.FindStampedValue(principal, CanonicalSecurityActor.CanonicalActorClaim));
        Assert.Equal(
            "https://issuer.example",
            CanonicalSecurityActor.FindStampedValue(principal, "honua:issuer"));
        Assert.Equal("public", CanonicalSecurityActor.FindStampedValue(
            principal,
            CanonicalSecurityActor.EffectiveTenantClaim));
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /binding")]
    public async Task BearerTenantClaim_StampsSameEffectiveTenantOnPrincipal()
    {
        var principal = AuthenticatedPrincipal(
            claims: ("tid", "tenant-a"),
            authenticationType: "Bearer");

        var client = await CreateAppAsync(principal);
        var response = await client.GetAsync("/binding");

        Assert.Equal("tenant-a|tenant-a", await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task Anonymous_FallsBackToConfiguredDefaultTenant()
    {
        var client = await CreateAppAsync(principal: null);
        var response = await client.GetAsync("/tenant");

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Default:public", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task Anonymous_NoDefaultConfigured_LeavesTenantContextAnonymous()
    {
        var client = await CreateAppAsync(principal: null, configureOptions: opt => opt.DefaultTenantId = null);
        var response = await client.GetAsync("/tenant");

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("Anonymous:<null>", body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task RequireTenantId_ReturnsFalseWithReason_WhenAnonymousAndNoDefault()
    {
        var client = await CreateAppAsync(principal: null, configureOptions: opt => opt.DefaultTenantId = null);
        var response = await client.GetAsync("/tenant-require");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("anonymous request", body, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /tenant")]
    public async Task PerRequestIsolation_NoLeakBetweenConcurrentTenants()
    {
        // Send two interleaved requests with different principals. Because the
        // tenant context is scoped per request, neither response should observe
        // the other's tenant id.
        var principalA = AuthenticatedPrincipal(claims: ("tid", "tenant-alpha"));
        var principalB = AuthenticatedPrincipal(claims: ("tid", "tenant-beta"));

        // The injection middleware uses the X-Test-Principal header to select which
        // principal to attach so a single TestServer can serve both requests.
        var client = await CreateMultiPrincipalAppAsync(
            principals: new Dictionary<string, ClaimsPrincipal?>
            {
                ["alpha"] = principalA,
                ["beta"] = principalB,
            });

        using var reqA = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        reqA.Headers.Add("X-Test-Principal", "alpha");
        using var reqB = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        reqB.Headers.Add("X-Test-Principal", "beta");

        var taskA = client.SendAsync(reqA);
        var taskB = client.SendAsync(reqB);
        await Task.WhenAll(taskA, taskB);

        var bodyA = await taskA.Result.Content.ReadAsStringAsync();
        var bodyB = await taskB.Result.Content.ReadAsStringAsync();

        Assert.Equal("Claim:tenant-alpha", bodyA);
        Assert.Equal("Claim:tenant-beta", bodyB);
    }

    private static ClaimsPrincipal AuthenticatedPrincipal(
        (string Type, string Value) claims,
        string[]? roles = null,
        string authenticationType = "TestAuth")
        => AuthenticatedPrincipal(new[] { claims }, roles, authenticationType);

    private static ClaimsPrincipal AuthenticatedPrincipal(
        IEnumerable<(string Type, string Value)> claims,
        string[]? roles = null,
        string authenticationType = "TestAuth")
    {
        var claimList = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
        };
        foreach (var (type, value) in claims)
        {
            claimList.Add(new Claim(type, value));
        }
        if (roles is not null)
        {
            foreach (var role in roles)
            {
                claimList.Add(new Claim(ClaimTypes.Role, role));
            }
        }

        var identity = new ClaimsIdentity(claimList, authenticationType);
        return new ClaimsPrincipal(identity);
    }

    private static Task<HttpClient> CreateAppAsync(
        ClaimsPrincipal? principal,
        Action<TenantContextOptions>? configureOptions = null,
        bool useDefaultOptions = false)
        => CreateMultiPrincipalAppAsync(
            principals: new Dictionary<string, ClaimsPrincipal?> { ["default"] = principal },
            defaultPrincipalKey: "default",
            configureOptions: configureOptions,
            useDefaultOptions: useDefaultOptions);

    private static async Task<HttpClient> CreateMultiPrincipalAppAsync(
        Dictionary<string, ClaimsPrincipal?> principals,
        string? defaultPrincipalKey = null,
        Action<TenantContextOptions>? configureOptions = null,
        bool useDefaultOptions = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var config = new ConfigurationBuilder().Build();
        builder.Services.AddHonuaTenantContext(config, opt =>
        {
            // Existing tests exercise the explicitly enabled multi-tenant boundary.
            if (!useDefaultOptions)
            {
                opt.Enabled = true;
            }
            configureOptions?.Invoke(opt);
        });

        var app = builder.Build();

        // Test-only principal injection middleware. Selects the principal via the
        // X-Test-Principal header (or the default key when absent) and attaches it
        // to HttpContext.User before the tenant middleware runs.
        app.Use(async (ctx, next) =>
        {
            using var requestActivity = new Activity("tenant-middleware-test");
            requestActivity.Start();
            string? key = ctx.Request.Headers.TryGetValue("X-Test-Principal", out var hv) && hv.Count > 0
                ? hv[0]
                : defaultPrincipalKey;

            if (key is not null && principals.TryGetValue(key, out var principal) && principal is not null)
            {
                ctx.User = principal;
            }

            await next();
        });

        app.UseHonuaTenantContext();

        app.MapGet("/tenant", (ITenantContext tenant) =>
        {
            var id = tenant.TenantId ?? "<null>";
            return Results.Text($"{tenant.Source}:{id}");
        });

        app.MapGet("/tenant-activity", () =>
            Results.Text(Activity.Current?.GetTagItem(HonuaTelemetry.Tags.TenantId)?.ToString() ?? "<null>"));

        app.MapGet("/tenant-require", (ITenantContext tenant) =>
        {
            if (!tenant.RequireTenantId(out var tenantId, out var reason))
            {
                return Results.BadRequest(reason);
            }

            return Results.Text(tenantId);
        });

        app.MapGet("/binding", (HttpContext context, ITenantContext tenant) =>
        {
            var effective = context.User.FindFirst("honua:effective_tenant")?.Value ?? "<null>";
            return Results.Text($"{tenant.TenantId ?? "<null>"}|{effective}");
        });

        app.MapGet("/api/v1/admin/oidc/providers", (ITenantContext tenant) =>
                Results.Text($"{tenant.Source}:{tenant.TenantId ?? "<null>"}"))
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance);

        app.MapGet("/api/v1.0/admin/oidc/providers", (ITenantContext tenant) =>
                Results.Text($"{tenant.Source}:{tenant.TenantId ?? "<null>"}"))
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance);

        app.MapGet("/api/v1/admin/metadata/layers/{storageLayerId:int}/fields", (ITenantContext tenant) =>
            Results.Text($"{tenant.Source}:{tenant.TenantId ?? "<null>"}"));

        await app.StartAsync();
        return app.GetTestClient();
    }
}
