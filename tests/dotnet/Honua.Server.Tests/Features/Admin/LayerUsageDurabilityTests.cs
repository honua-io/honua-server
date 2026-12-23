// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class LayerUsageDurabilityTests : IAsyncLifetime
{
    private const string RollupPath = "/api/v1/admin/usage/layers";
    private const string ExportPath = "/api/v1/admin/usage/layers/export";
    private const string GetMapPath =
        $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0"
        + "&BBOX=-90,-180,90,180&WIDTH=64&HEIGHT=64&CRS=EPSG:4326&STYLES=&FORMAT=image/png"
        + $"&LAYERS={WebAppFixture.TestOgcLayerName}";
    private const string GetFeaturePath =
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&COUNT=1&TYPENAMES={WebAppFixture.TestOgcLayerName}";
    private static readonly TimeSpan RecordDeadline = TimeSpan.FromSeconds(30);

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestAuthorization()
        .UsePrivateDatabase()
        .ConfigureWebHost(static builder =>
        {
            builder.UseSetting("Observability:LayerUsage:Enabled", "true");
            builder.UseSetting("Observability:LayerUsage:SampleRate", "1.0");
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/usage/layers")]
    [Endpoint("GET /api/v1/admin/usage/layers/export")]
    public async Task GetRollup_AfterServerRestart_StillCountsMapAndFeatureRequestsByLayerAndCaller()
    {
        using (var identified = _fixture.CreateAdminClient())
        {
            await ReadOkAsync(identified, GetMapPath);
        }

        using (var anonymous = _fixture.CreateClient())
        {
            await ReadOkAsync(anonymous, GetFeaturePath);
        }

        await WaitForRecordedRequestsAsync(expected: 2);
        await _fixture.RestartHostAsync();
        var rollup = await WaitForRecordedRequestsAsync(expected: 2);

        var layer = rollup.GetProperty("layers").EnumerateArray().Should().ContainSingle().Subject;
        layer.GetProperty("layerId").GetString().Should().Be(WebAppFixture.TestOgcLayerName);
        layer.GetProperty("requestCount").GetInt64().Should().Be(2);
        layer.GetProperty("errorCount").GetInt64().Should().Be(0);

        var records = await ReadExportAsync();
        var mapRequest = records.Should().ContainSingle(static record => Text(record, "operation") == "GetMap").Subject;
        var featureRequest = records.Should().ContainSingle(static record => Text(record, "operation") == "GetFeature").Subject;
        Text(featureRequest, "callerId").Should().Be("anonymous");
        Text(mapRequest, "callerId").Should().NotBeNullOrEmpty().And.NotBe("anonymous");
        mapRequest.GetProperty("bytes").GetInt64().Should().BePositive();
        Text(mapRequest, "bbox").Should().Be("-90,-180,90,180");
    }

    private async Task<JsonElement> WaitForRecordedRequestsAsync(long expected)
    {
        using var admin = _fixture.CreateAdminClient();
        using var deadline = new CancellationTokenSource(RecordDeadline);
        while (true)
        {
            var rollup = JsonElement.Parse(await ReadOkAsync(admin, RollupPath));
            var recorded = rollup.GetProperty("totalSampledRequests").GetInt64();
            if (recorded >= expected || deadline.IsCancellationRequested)
            {
                recorded.Should().Be(expected);
                return rollup;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private async Task<JsonElement[]> ReadExportAsync()
    {
        using var admin = _fixture.CreateAdminClient();
        return (await ReadOkAsync(admin, ExportPath))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => JsonElement.Parse(line))
            .ToArray();
    }

    private static async Task<string> ReadOkAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static string? Text(JsonElement record, string property) => record.GetProperty(property).GetString();
}
