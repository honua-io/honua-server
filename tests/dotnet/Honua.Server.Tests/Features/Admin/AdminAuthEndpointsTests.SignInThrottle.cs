// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminAuthEndpointsTests
{
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Configuration)]
    public sealed class SignInThrottle
    {
        private const int Colleagues = 12;

        [IntegrationTest]
        [Endpoint("POST /api/v1/admin/auth/session")]
        [Endpoint("GET /api/v1/admin/auth/csrf")]
        public async Task PasswordSignIn_ColleaguesBehindOneOfficeAddress_AreAllAdmitted()
        {
            await using var fixture = CreateBaseFixture()
                .ConfigureWebHost(builder => builder.UseSetting("RateLimiting:Throttles:Enabled", "true"))
                .ConfigureServices(services => services.AddSingleton<IStartupFilter>(
                    new RemoteAddressStartupFilter(IPAddress.Parse("203.0.113.60"))));
            await fixture.InitializeAsync();

            var statuses = new List<HttpStatusCode>();
            for (var colleague = 0; colleague < Colleagues; colleague++)
            {
                using var browser = fixture.CreateClient();
                browser.BaseAddress = new Uri("https://localhost");
                await BrowserCsrf.SetHeaderAsync(browser);
                using var response = await browser.PostAsJsonAsync("/api/v1/admin/auth/session", new { password = "test-admin-key" });
                statuses.Add(response.StatusCode);
            }

            statuses.Should().AllBeEquivalentTo(HttpStatusCode.NoContent);
        }

        [IntegrationTheory]
        [InlineData("/admin/auth/callback", nameof(EndpointThrottle.SingleSignOn))]
        [InlineData("/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/authorize-url", nameof(EndpointThrottle.SingleSignOn))]
        [InlineData("/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token", nameof(EndpointThrottle.SingleSignOn))]
        [InlineData("/api/v{version:apiVersion}/admin/auth/session", nameof(EndpointThrottle.PasswordSignIn))]
        [InlineData("/api/v{version:apiVersion}/admin/auth/password-token", nameof(EndpointThrottle.PasswordSignIn))]
        [InlineData("/api/v{version:apiVersion}/admin/auth/bearer", nameof(EndpointThrottle.BearerIssuance))]
        [InlineData("/sharing/rest/generateToken", nameof(EndpointThrottle.PortalToken))]
        [Endpoint("GET /admin/auth/callback")]
        [Endpoint("POST /sharing/rest/generateToken")]
        public async Task CredentialEndpoints_CarryTheirNamedThrottle(string route, string throttleName)
        {
            await using var fixture = CreateBaseFixture();
            await fixture.InitializeAsync();

            var throttles = fixture.Services.GetServices<EndpointDataSource>()
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(endpoint => string.Equals(endpoint.RoutePattern.RawText, route, StringComparison.Ordinal)
                    && endpoint.Metadata.GetMetadata<RateLimitAttribute>() is not null)
                .Select(endpoint => endpoint.Metadata.GetMetadata<RateLimitAttribute>()!.Throttle)
                .ToList();

            throttles.Should().NotBeEmpty().And.AllBeEquivalentTo(Enum.Parse<EndpointThrottle>(throttleName));
        }
    }


    // The in-process test transport leaves RemoteIpAddress empty; Kestrel always sets it.
    private sealed class RemoteAddressStartupFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = address;
                await nextMiddleware(context).ConfigureAwait(false);
            });
            next(app);
        };
    }
}
