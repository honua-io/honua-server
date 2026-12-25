// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class DuplicateReadPolicyTests : IAsyncLifetime
{
    private const string AdminPassword = "duplicate-read-policy-admin-key";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("/api/v1/admin/rls-policies", """{"role":"crew","service":"*","layer":"*","attribute":"category","claimType":"category"}""")]
    [InlineData("/api/v1/admin/field-mask-policies", """{"role":"crew","service":"*","layer":"*","attribute":"description"}""")]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/rls-policies")]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    public async Task CreatePolicy_ThatExists_AnswersABadRequestThatSaysSo(string route, string body)
    {
        using var admin = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var first = await PostAsync(admin, route, body);
        first.StatusCode.Should().Be(HttpStatusCode.Created);

        using var second = await PostAsync(admin, route, body);

        second.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await second.Content.ReadAsStringAsync()).Should().Contain("already exists");
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string route, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.PostAsync(route, content);
    }
}
