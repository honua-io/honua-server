// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

// Two hosts on one database are two tasks: settings saved through one apply on the other at its next poll,
// through the shared configuration middleware, the Postgres store and the protocol routes, with no restart.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class RuntimeServerSettingsTwoTaskTests : IAsyncLifetime
{
    private const string AdminPassword = "runtime-settings-two-task-admin-key";
    private static readonly TimeSpan PropagationDeadline = TimeSpan.FromSeconds(15);

    private readonly DirectoryInfo _keyRing = Directory.CreateDirectory(
        Path.Join(Path.GetTempPath(), "honua-settings-two-task-keys-" + Guid.NewGuid().ToString("N")));
    private WebAppFixture _taskA = null!;
    private WebAppFixture _taskB = null!;

    public async Task InitializeAsync()
    {
        _taskA = NewTaskHost(_keyRing).UsePrivateDatabase();
        await _taskA.InitializeAsync();
        _taskB = NewTaskHost(_keyRing).UseDatabaseOf(_taskA.Postgres).ShareSchemaWith(_taskA);
        await _taskB.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _taskB.DisposeAsync();
        await _taskA.DisposeAsync();
        _keyRing.Delete(recursive: true);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/server/settings")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /api/v1/open-data/datasets")]
    public async Task SettingsSavedOnTaskA_ApplyToProtocolRoutesOnTaskB()
    {
        using var adminA = _taskA.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var adminB = _taskB.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var anonymousB = _taskB.CreateClient();
        (await AdvertisedMaxRecordCountAsync(adminB)).Should().BeGreaterThan(50);

        using var content = new StringContent("""{"defaultMaxRecordCount":50,"publicCatalogEnabled":false}""", Encoding.UTF8, "application/json");
        using var put = await adminA.PutAsync("/api/v1/admin/server/settings", content);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        (await EventuallyAsync(() => AdvertisedMaxRecordCountAsync(adminB), 50)).Should().Be(50);
        (await EventuallyAsync(() => CatalogStatusAsync(anonymousB), HttpStatusCode.NotFound)).Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<int> AdvertisedMaxRecordCountAsync(HttpClient client)
    {
        using var response = await client.GetAsync($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("maxRecordCount", out var maxRecordCount).Should().BeTrue(body);
        return maxRecordCount.GetInt32();
    }

    private static async Task<HttpStatusCode> CatalogStatusAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/open-data/datasets");
        return response.StatusCode;
    }

    // Task B serves the generation its poller last observed, so a change from task A applies within a poll.
    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, T expected)
    {
        var clock = Stopwatch.StartNew();
        var value = await read();
        while (!EqualityComparer<T>.Default.Equals(value, expected) && clock.Elapsed < PropagationDeadline)
        {
            await Task.Delay(100);
            value = await read();
        }

        return value;
    }

    private static WebAppFixture NewTaskHost(DirectoryInfo keyRing)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("ConfigurationGeneration:PollInterval", "00:00:00.100");
            })
            .ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IDataProtectionProvider>(
                _ => DataProtectionProvider.Create(keyRing, builder => builder.SetApplicationName("Honua.Server")))));
}
