// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class RuntimeServerSettingsEndpointsTests
{
    private const string AdminPassword = "runtime-settings-test-admin-key";
    private const string SettingsPath = "/api/v1/admin/server/settings";
    private const string Token = "basemap-provider-token-1";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/server/settings")]
    public async Task Get_BeforeAnyChange_ReportsConfiguredDefaults()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        var data = await GetSettingsAsync(admin);

        data.GetProperty("source").GetString().Should().Be("configuration");
        data.GetProperty("publicCatalogEnabled").GetBoolean().Should().BeTrue();
        data.GetProperty("basemapTokenConfigured").GetBoolean().Should().BeFalse();
        data.GetProperty("defaultMaxRecordCount").GetInt32().Should().Be(data.GetProperty("maxRecordCountLimit").GetInt32());
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    [Endpoint("GET /api/v1/admin/server/settings")]
    [Endpoint("GET /api/v1/console/session")]
    public async Task Put_Basemap_ReachesTheConsoleSessionWithoutReturningTheToken()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var put = await PutAsync(admin, $$"""{"defaultBasemapUrl":"https://tiles.example.com/{z}/{x}/{y}.png?key={token}","basemapToken":"{{Token}}"}""");
        using var get = await admin.GetAsync(SettingsPath);
        using var session = await admin.GetAsync("/api/v1/console/session");

        put.Be200Ok();
        (await put.Content.ReadAsStringAsync()).Should().NotContain(Token);
        var settingsBody = await get.Content.ReadAsStringAsync();
        settingsBody.Should().NotContain(Token);
        using var settings = JsonDocument.Parse(settingsBody);
        settings.RootElement.GetProperty("data").GetProperty("basemapTokenConfigured").GetBoolean().Should().BeTrue();
        settings.RootElement.GetProperty("data").GetProperty("source").GetString().Should().Be("runtime");
        using var sessionDocument = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        sessionDocument.RootElement.GetProperty("data").GetProperty("defaultBasemapUrl").GetString()
            .Should().Be($"https://tiles.example.com/{{z}}/{{x}}/{{y}}.png?key={Token}");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    public async Task Put_EmptyToken_RemovesItAndOmittedFieldsKeepTheirValues()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);
        using var first = await PutAsync(admin, $$"""{"publicCatalogEnabled":false,"basemapToken":"{{Token}}"}""");

        using var second = await PutAsync(admin, """{"basemapToken":""}""");

        second.Be200Ok();
        var data = await GetSettingsAsync(admin);
        data.GetProperty("basemapTokenConfigured").GetBoolean().Should().BeFalse();
        data.GetProperty("publicCatalogEnabled").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    [Endpoint("GET /api/v1/open-data/datasets")]
    public async Task Put_PublicCatalogOff_ClosesTheAnonymousCatalogWithoutRestart()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);
        using var anonymous = fixture.CreateClient();
        using var before = await anonymous.GetAsync("/api/v1/open-data/datasets");

        using var off = await PutAsync(admin, """{"publicCatalogEnabled":false}""");
        using var closed = await anonymous.GetAsync("/api/v1/open-data/datasets");
        using var on = await PutAsync(admin, """{"publicCatalogEnabled":true}""");
        using var reopened = await anonymous.GetAsync("/api/v1/open-data/datasets");

        before.StatusCode.Should().Be(HttpStatusCode.OK);
        off.Be200Ok();
        closed.StatusCode.Should().Be(HttpStatusCode.NotFound);
        on.Be200Ok();
        reopened.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    public async Task Put_RecordCount_ChangesTheQueryLimitWithoutRestart()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);
        var validator = fixture.Services.GetRequiredService<ICommonQueryValidator>();
        var configured = validator.QueryLimits.MaxRecordCount;

        using var put = await PutAsync(admin, """{"defaultMaxRecordCount":250}""");

        put.Be200Ok();
        configured.Should().BeGreaterThan(250);
        validator.QueryLimits.MaxRecordCount.Should().Be(250);
        validator.ValidatePagination(0, 251).IsValid.Should().BeFalse();
        validator.ValidatePagination(0, 250).IsValid.Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("""{"defaultBasemapUrl":"http://tiles.example.com/{z}/{x}/{y}.png"}""", "defaultBasemapUrl")]
    [InlineData("""{"defaultBasemapUrl":"/tiles/{z}/{x}/{y}.png"}""", "defaultBasemapUrl")]
    [InlineData("""{"defaultBasemapUrl":"https://user:secret@tiles.example.com/"}""", "defaultBasemapUrl")]
    [InlineData("""{"defaultMaxRecordCount":0}""", "defaultMaxRecordCount")]
    [InlineData("""{"defaultMaxRecordCount":100000000}""", "defaultMaxRecordCount")]
    [InlineData("""{"basemapToken":"   "}""", "basemapToken")]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    public async Task Put_InvalidSettings_AnswersBadRequestAndKeepsTheStoredSettings(string payload, string reason)
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var response = await PutAsync(admin, payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(reason);
        (await GetSettingsAsync(admin)).GetProperty("source").GetString().Should().Be("configuration");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    public async Task Put_UnknownField_IsRefused()
    {
        await using var fixture = await StartAsync();
        using var admin = CreateAdminClient(fixture);

        using var response = await PutAsync(admin, """{"publicCatalogEnabled":false,"publicCatalog":false}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetSettingsAsync(admin)).GetProperty("publicCatalogEnabled").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    public async Task Put_WithoutAdministratorCredentials_IsRefused()
    {
        await using var fixture = await StartAsync();
        using var anonymous = fixture.CreateClient();
        using var admin = CreateAdminClient(fixture);

        using var response = await PutAsync(anonymous, """{"publicCatalogEnabled":false}""");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        (await GetSettingsAsync(admin)).GetProperty("publicCatalogEnabled").GetBoolean().Should().BeTrue();
    }

    private static async Task<WebAppFixture> StartAsync()
    {
        var fixture = new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        }).ConfigureServices(services =>
        {
            // Each host keeps its own settings; the shared test database would carry them between tests.
            services.RemoveAll<IRuntimeServerSettingsStore>();
            services.AddSingleton<IRuntimeServerSettingsStore>(new InMemoryRuntimeServerSettingsStore());
        });
        await fixture.InitializeAsync();
        return fixture;
    }

    private static HttpClient CreateAdminClient(WebAppFixture fixture)
        => fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PutAsync(SettingsPath, content);
    }

    private static async Task<JsonElement> GetSettingsAsync(HttpClient admin)
    {
        using var response = await admin.GetAsync(SettingsPath);
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }
}
