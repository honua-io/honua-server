// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Server.Features.Admin.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class RuntimeCorsEndpointsTests
{
    private const string AdminPassword = "runtime-cors-test-admin-key";
    private const string CorsPath = "/api/v1/admin/security/cors";
    private const string ConfiguredOrigin = "https://console.example.com";
    private const string RuntimeOrigin = "https://maps.example.org";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/security/cors")]
    [Endpoint("PUT /api/v1/admin/security/cors")]
    public async Task Put_ReplacesConfiguredOriginsForTheNextPreflight()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);
        using var anonymous = fixture.CreateClient();
        var before = await AllowedOriginAsync(anonymous, RuntimeOrigin);

        using var put = await PutAsync(admin, $$"""{"allowedOrigins":["{{RuntimeOrigin}}"],"preflightMaxAgeMinutes":15}""");
        using var get = await admin.GetAsync(CorsPath);

        before.Should().BeNull();
        put.Be200Ok();
        (await AllowedOriginAsync(anonymous, RuntimeOrigin)).Should().Be(RuntimeOrigin);
        (await AllowedOriginAsync(anonymous, ConfiguredOrigin)).Should().BeNull();
        using var document = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("source").GetString().Should().Be("runtime");
        data.GetProperty("preflightMaxAgeMinutes").GetInt32().Should().Be(15);
        data.GetProperty("updatedBy").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/security/cors")]
    public async Task Get_BeforeAnyChange_ReportsConfiguredOrigins()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var response = await admin.GetAsync(CorsPath);

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        data.GetProperty("source").GetString().Should().Be("configuration");
        data.GetProperty("allowedOrigins").EnumerateArray().Select(origin => origin.GetString()).Should().Equal(ConfiguredOrigin);
    }

    [IntegrationTheory]
    [InlineData("""{"allowedOrigins":["https://*.example.org"],"allowCredentials":true}""", "wildcard")]
    [InlineData("""{"allowedOrigins":["*"]}""", "not supported")]
    [InlineData("""{"allowedOrigins":["https://maps.example.org/app"]}""", "not supported")]
    [InlineData("""{"allowedOrigins":["ftp://maps.example.org"]}""", "not supported")]
    [InlineData("""{"allowedOrigins":[" "]}""", "blank")]
    [InlineData("""{"allowCredentials":false}""", "required")]
    [InlineData("""{"allowedOrigins":[],"preflightMaxAgeMinutes":-1}""", "preflightMaxAgeMinutes")]
    [Endpoint("PUT /api/v1/admin/security/cors")]
    public async Task Put_UnsupportedSettings_AnswersBadRequestAndKeepsConfiguredOrigins(string payload, string reason)
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var response = await PutAsync(admin, payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(reason);
        using var anonymous = fixture.CreateClient();
        (await AllowedOriginAsync(anonymous, ConfiguredOrigin)).Should().Be(ConfiguredOrigin);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/security/cors")]
    public async Task Put_WithoutAdministratorCredentials_IsRefused()
    {
        await using var fixture = await StartAsync();
        using var anonymous = fixture.CreateClient();

        using var response = await PutAsync(anonymous, $$"""{"allowedOrigins":["{{RuntimeOrigin}}"]}""");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        (await AllowedOriginAsync(anonymous, RuntimeOrigin)).Should().BeNull();
    }

    private static async Task<WebAppFixture> StartAsync()
    {
        var fixture = new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            builder.UseSetting("Cors:AllowedOrigins:0", ConfiguredOrigin);
        }).ConfigureServices(services =>
        {
            // Each host keeps its own settings; the shared test database would carry them between tests.
            services.RemoveAll<IRuntimeCorsSettingsStore>();
            services.AddSingleton<IRuntimeCorsSettingsStore>(new InMemoryRuntimeCorsSettingsStore());
        });
        await fixture.InitializeAsync();
        return fixture;
    }

    private static HttpClient CreateAdminClient(WebAppFixture fixture)
        => fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PutAsync(CorsPath, content);
    }

    private static async Task<string?> AllowedOriginAsync(HttpClient client, string origin)
    {
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/admin/auth/config");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        using var response = await client.SendAsync(preflight);
        return response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values.Single() : null;
    }
}
