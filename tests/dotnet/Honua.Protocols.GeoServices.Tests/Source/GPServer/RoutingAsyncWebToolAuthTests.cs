// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

public sealed class RoutingAsyncWebToolAuthFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
        builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
    });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.GPServer)]
public sealed class RoutingAsyncWebToolAuthTests(RoutingAsyncWebToolAuthFixture fixture)
    : IClassFixture<RoutingAsyncWebToolAuthFixture>
{
    private const string ServiceId = WebAppFixture.TestServiceId;

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/{taskName}/submitJob")]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/{taskName}/submitJob")]
    public async Task SubmitJobAlias_AnonymousCaller_ReturnsGeoServices499BeforeInputParsing()
    {
        using var client = fixture.App.CreateClient();
        client.DefaultRequestHeaders.Clear();
        var path = $"/rest/services/{ServiceId}/NAServer/FindClosestFacilities/submitJob";

        using var post = await client.PostAsync(
            path,
            new StringContent("not-form-encoded", Encoding.UTF8, "text/plain"));
        using var get = await client.GetAsync($"{path}?f=json");

        await post.AssertGeoServicesErrorAsync(499);
        await get.AssertGeoServicesErrorAsync(499);
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/{taskName}/submitJob")]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/{taskName}/submitJob")]
    public async Task SubmitJobAlias_ReadOnlyApiKey_ReturnsGeoServices403BeforeInputParsing()
    {
        var store = fixture.App.Services.GetRequiredService<IAdminApiKeyStore>();
        var readKey = await store.CreateAsync(
            "routing-async-readonly",
            ["admin:read"],
            DateTimeOffset.UtcNow.AddMinutes(5),
            "test",
            CancellationToken.None);

        using var client = fixture.App.CreateClient();
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-API-Key", readKey.Key);
        var path = $"/rest/services/{ServiceId}/NAServer/FindClosestFacilities/submitJob";

        using var post = await client.PostAsync(
            path,
            new StringContent("not-form-encoded", Encoding.UTF8, "text/plain"));
        using var get = await client.GetAsync($"{path}?f=json");

        await post.AssertGeoServicesErrorAsync(403);
        await get.AssertGeoServicesErrorAsync(403);
    }
}
