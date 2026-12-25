// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class GeoServerCuratedImportIntegrationTests : IAsyncLifetime
{
    private readonly GeoServerFixture _geoServer = new(seedCuratedData: true);
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public GeoServerCuratedImportIntegrationTests()
    {
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ConfigureWebHost(builder => builder.ConfigureAppConfiguration((_, configurationBuilder) =>
            {
                configurationBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [GeoServerImportExecutionSettings.AllowUnsafeLocalUrlsInTestEnvironmentKey] = bool.TrueString
                });
            }));
    }

    public async Task InitializeAsync()
    {
        await _geoServer.InitializeAsync();
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _geoServer.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/discover")]
    public async Task Discover_CuratedHarness_ReturnsSeededWorkspaceResources()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/import/geoserver/discover", new
        {
            GeoServerRestUrl = _geoServer.RestUrl,
            Username = _geoServer.Username,
            Password = _geoServer.Password,
            IncludeCompatibilityAnalysis = true,
            IncludeStyleContent = true,
            TimeoutSeconds = 120
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        payload.Should().NotBeNull();

        var workspaceNames = payload!.RootElement.GetProperty("workspaces").EnumerateArray()
            .Select(element => element.GetProperty("name").GetString())
            .ToArray();

        workspaceNames.Should().Contain(GeoServerFixture.CuratedWorkspaceName);
        workspaceNames.Should().Contain(GeoServerFixture.EmptyWorkspaceName);

        payload.RootElement.GetProperty("dataStores").EnumerateArray()
            .Where(element => element.GetProperty("workspaceName").GetString() == GeoServerFixture.EmptyWorkspaceName)
            .Should().BeEmpty();

        payload.RootElement.GetProperty("layers").EnumerateArray()
            .Where(element => element.GetProperty("workspaceName").GetString() == GeoServerFixture.EmptyWorkspaceName)
            .Should().BeEmpty();

        var dataStore = payload.RootElement.GetProperty("dataStores").EnumerateArray()
            .Single(element =>
                element.GetProperty("workspaceName").GetString() == GeoServerFixture.CuratedWorkspaceName &&
                element.GetProperty("name").GetString() == GeoServerFixture.CuratedDataStoreName);

        dataStore.GetProperty("type").GetString().Should().Be("Shapefile");

        var layer = payload.RootElement.GetProperty("layers").EnumerateArray()
            .Single(element =>
                element.GetProperty("workspaceName").GetString() == GeoServerFixture.CuratedWorkspaceName &&
                element.GetProperty("name").GetString() == GeoServerFixture.CuratedLayerName);

        layer.GetProperty("dataStoreName").GetString().Should().Be(GeoServerFixture.CuratedDataStoreName);
        var featureType = layer.GetProperty("featureType");
        featureType.GetProperty("attributeNames").GetArrayLength().Should().BePositive();
        featureType.GetProperty("computedAttributeNames").GetArrayLength().Should().Be(0);
        layer.GetProperty("defaultStyle").GetString().Should().Be(GeoServerFixture.CuratedQualifiedDefaultStyleName);
        layer.GetProperty("alternativeStyles").EnumerateArray()
            .Select(element => element.GetString())
            .Should().Contain(GeoServerFixture.CuratedAlternativeStyleName);

        var style = payload.RootElement.GetProperty("styles").EnumerateArray()
            .Single(element =>
                GetOptionalStringProperty(element, "workspaceName") == GeoServerFixture.CuratedWorkspaceName &&
                element.GetProperty("name").GetString() == GeoServerFixture.CuratedWorkspaceStyleName);

        style.GetProperty("format").GetString().Should().Be("sld");
        style.GetProperty("sldContent").GetString().Should().Contain("#f36f21");

        var layerGroup = payload.RootElement.GetProperty("layerGroups").EnumerateArray()
            .Single(element =>
                GetOptionalStringProperty(element, "workspaceName") == GeoServerFixture.CuratedWorkspaceName &&
                element.GetProperty("name").GetString() == GeoServerFixture.CuratedLayerGroupName);

        layerGroup.GetProperty("layers").EnumerateArray()
            .Select(element => element.GetProperty("name").GetString())
            .Should().Contain(GeoServerFixture.CuratedQualifiedLayerName);
    }

    private static string? GetOptionalStringProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
