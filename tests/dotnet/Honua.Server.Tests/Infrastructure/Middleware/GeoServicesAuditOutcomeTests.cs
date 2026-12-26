// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Infrastructure.Middleware;

public sealed class GeoServicesAuditHost : IAsyncLifetime
{
    internal WebAppFixture App { get; }

    internal AuditEventCollector Audit { get; } = new();

    public GeoServicesAuditHost()
        => App = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(Audit);
            })
            .ConfigureWebHost(static builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting("Authentication:PortalToken:RequireHttps", "false");
            });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class GeoServicesAuditOutcomeTests(GeoServicesAuditHost host) : IClassFixture<GeoServicesAuditHost>
{
    private const string TokenPath = "/sharing/rest/generateToken";
    private const string QueryPath = "/rest/services/test/FeatureServer/0/query";

    [IntegrationTheory]
    [InlineData(WebAppFixture.SharedAdminPassword, AuditOutcome.Success)]
    [InlineData("another-password", AuditOutcome.Failure)]
    [Endpoint("POST /sharing/rest/generateToken")]
    public async Task TokenRequest_RecordsTheOutcomeTheAnswerReports(string password, AuditOutcome expected)
    {
        host.Audit.Events.Clear();
        using var client = host.App.CreateClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "admin",
            ["password"] = password,
            ["client"] = "referer",
            ["referer"] = "https://app.example.com/",
            ["f"] = "json",
        });

        using var response = await client.PostAsync(TokenPath, form);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Audit.Events.Should().ContainSingle(item => item.Action == "auth.token.issue").Which.Outcome.Should().Be(expected);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task QueryWithAnUnknownKey_RecordsOneAuthenticationFailure()
    {
        host.Audit.Events.Clear();
        using var client = host.App.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", "unknown-key");

        using var response = await client.GetAsync($"{QueryPath}?where=1%3D1&f=json");

        host.Audit.Events.Should().ContainSingle(item => item.Action == "auth.failure").Which.Outcome.Should().Be(AuditOutcome.Failure);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task AnsweredQuery_RecordsNoAuthenticationFailure()
    {
        host.Audit.Events.Clear();
        using var client = host.App.CreateAdminClient();

        using var response = await client.GetAsync($"{QueryPath}?where=1%3D1&f=json");

        (await response.Content.ReadAsStringAsync()).Should().Contain("\"features\"");
        host.Audit.Events.Should().NotContain(item => item.Action == "auth.failure" || item.Action == "auth.denied");
    }
}
