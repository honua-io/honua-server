// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerDeepProbeFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            capabilities: ["Query", "Create", "Update", "Delete", "Editing", "Sync", "Extract"]);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerDeepProbeIntegrationTests(FeatureServerDeepProbeFixture fixture)
    : IClassFixture<FeatureServerDeepProbeFixture>
{
    private const string LayerPath = "/rest/services/test/FeatureServer/0";
    private const string ServicePath = "/rest/services/test/FeatureServer";
    private const string GeometryPath = "/rest/services/Utilities/Geometry/GeometryServer";

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_OverflowingDistanceUnitConversion_ReturnsBadRequest()
    {
        var url = $"{LayerPath}/query?where=1%3D1&f=json&distance=1e308&units=esriSRUnit_StatuteMile" +
                  "&geometry=0,0&geometryType=esriGeometryPoint";

        using var response = await fixture.App.Client.GetAsync(url);

        await AssertGsrErrorCodeAsync(response, 400);
    }

    [IntegrationTest]
    [Operation(Operations.QueryBins)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryBins")]
    public async Task QueryBins_DoubleRangeFixedBoundaries_ReturnsOkWithoutOverflow()
    {
        var bin = Uri.EscapeDataString("""{"fixedBoundariesBin":{"field":"objectid","boundaries":[-1e308,1e308]}}""");

        using var response = await fixture.App.Client.GetAsync($"{LayerPath}/queryBins?bin={bin}&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        document.RootElement.GetProperty("features").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.CreateReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/createReplica")]
    public async Task CreateReplica_OversizedReplicaName_ReturnsBadRequest()
    {
        var longName = new string('r', 300);
        using var content = new StringContent(
            $"f=json&layers=0&dataFormat=json&replicaName={longName}",
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        using var response = await fixture.App.Client.PostAsync($"{ServicePath}/createReplica", content);

        await AssertGsrErrorCodeAsync(response, 400);
    }

    [IntegrationTest]
    [Operation(Operations.Buffer)]
    [Endpoint("GET /rest/services/Utilities/Geometry/GeometryServer/buffer")]
    public async Task Buffer_ExcessiveDistanceOutsideProjectionDomain_ReturnsBadRequest()
    {
        var geometries = Uri.EscapeDataString("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0}]}""");
        var url = $"{GeometryPath}/buffer?geometries={geometries}&inSR=4326&distances=1e308&unit=9001&f=json";

        using var response = await fixture.App.Client.GetAsync(url);

        await AssertGsrErrorCodeAsync(response, 400);
    }

    private static async Task AssertGsrErrorCodeAsync(HttpResponseMessage response, int expectedCode)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be(expectedCode, body);
    }
}
