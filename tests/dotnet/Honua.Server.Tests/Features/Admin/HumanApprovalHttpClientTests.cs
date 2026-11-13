// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class HumanApprovalHttpClientTests
{
    [IntegrationTheory]
    [InlineData("TestServer")]
    [InlineData("Kestrel")]
    [Endpoint("POST /api/v1/admin/auth/logout")]
    public async Task AuthenticateAsync_ServerTransport_PreservesSessionAndCsrf(string transport)
    {
        using var provider = AdminAuthEndpointsTests.CreateStubFactory();
        var fixture = HumanApprovalHttpClient.Configure(new WebAppFixture(), provider)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "approval-transport-test-password");
            });
        if (transport == "Kestrel")
            fixture.UseKestrel();
        try
        {
            await fixture.InitializeAsync();

            using var approver = await HumanApprovalHttpClient.AuthenticateAsync(fixture, provider);
            approver.Client.BaseAddress!.Scheme.Should().Be("https");
            if (transport == "Kestrel")
            {
                var addresses = fixture.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses;
                addresses.Should().Contain(approver.Client.BaseAddress.GetLeftPart(UriPartial.Authority));
                using var loopback = fixture.Services.GetRequiredService<IHttpClientFactory>()
                    .CreateClient(AdminApiOperationExecutor.HttpClientName);
                using var replaySession = await loopback.GetAsync(new Uri(approver.Client.BaseAddress,
                    "/api/v1/admin/auth/session"));
                replaySession.StatusCode.Should().Be(HttpStatusCode.OK,
                    "operation replay must trust the fixture HTTPS endpoint");
                fixture.Client.BaseAddress!.Scheme.Should().Be("http");
                using var ordinaryClient = fixture.CreateClient();
                using var ordinarySession = await ordinaryClient.GetAsync("/api/v1/admin/auth/session");
                ordinarySession.StatusCode.Should().Be(HttpStatusCode.OK,
                    "adding the approval TLS listener must preserve existing HTTP fixture clients");
            }

            var csrf = approver.Client.DefaultRequestHeaders.GetValues("X-Honua-CSRF").Single();
            approver.Client.DefaultRequestHeaders.Remove("X-Honua-CSRF");
            using var refused = await approver.Client.PostAsync("/api/v1/admin/auth/logout", null);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            approver.Client.DefaultRequestHeaders.Add("X-Honua-CSRF", csrf);
            using var accepted = await approver.Client.PostAsync("/api/v1/admin/auth/logout", null);
            accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
