// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VectorTileServer;

[Collection("Database")]
[Protocol(TestProtocols.VectorTileServer)]
public sealed class VectorTileServerPrimaryPublicationTests :
    IClassFixture<VectorTileServerPrimaryPublicationTests.Fixture>
{
    private const int MixedFeatureStorageId = 61;
    private const int MixedVectorStorageId = 62;
    private const int RestrictedOpenStorageId = 63;
    private const int RestrictedPrivateStorageId = 64;
    private const string RefusedResourceId = "res-refused";
    private const string RefusedUnstyledResourceId = "res-refused-unstyled";
    private const string RefusedUnstyledSecondResourceId = "res-refused-unstyled-second";

    private readonly Fixture _fixture;

    public VectorTileServerPrimaryPublicationTests(Fixture fixture) => _fixture = fixture;

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    public async Task VectorTileServer_TwoLayerService_TileAndStyleCarryEveryLayer()
    {
        // Publication A (feature layer, index 0) and publication B (vector tile layer, index 1)
        // publish different resources, so the tile packs both layers in layer order, each named
        // for its layer, and the style binds a style layer to each source-layer.
        using var client = _fixture.App.CreateClient();

        var sourceLayers = await GetStyleSourceLayersAsync(client, "vts-mixed");
        var tile = await GetTileAsync(client, "vts-mixed");

        sourceLayers.Should().Equal("mixed-feature-layer", "mixed-vector-layer");
        tile.Should().Equal(
            NamedLayerBytes("mixed-feature-layer", MixedFeatureStorageId).Concat(NamedLayerBytes("mixed-vector-layer", MixedVectorStorageId)).ToArray());
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_AnonymousCallerWithoutAccessToVectorTileLayer_StyleAndTileUseSameAccessiblePublication()
    {
        // The EsriVectorTileLayer publication's resource denies anonymous access. An anonymous
        // caller must get the style AND the tiles of the next accessible publication (the
        // primary feature layer), never a style for one layer over tiles of another.
        using var client = _fixture.App.CreateClient();

        var styleName = await GetRootStyleNameAsync(client, "vts-restricted");
        var tile = await GetTileAsync(client, "vts-restricted");

        styleName.Should().Be("res-restricted-open-style");
        tile.Should().Equal(TileBytes(RestrictedOpenStorageId));
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_AuthenticatedCallerWithAccessToEveryLayer_StyleAndTileCarryEveryLayer()
    {
        using var client = _fixture.App.CreateAdminClient();

        var sourceLayers = await GetStyleSourceLayersAsync(client, "vts-restricted");
        var tile = await GetTileAsync(client, "vts-restricted");

        sourceLayers.Should().Equal("restricted-open-layer", "restricted-private-layer");
        tile.Should().Equal(
            NamedLayerBytes("restricted-open-layer", RestrictedOpenStorageId).Concat(NamedLayerBytes("restricted-private-layer", RestrictedPrivateStorageId)).ToArray());
    }

    [IntegrationTheory]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    [InlineData("/rest/services/vts-private/VectorTileServer?f=json")]
    [InlineData("/rest/services/vts-private/VectorTileServer/resources/styles/root.json")]
    public async Task VectorTileServer_AnonymousCallerOnPrivateService_AnswersAuthenticationRequired(string path)
    {
        // Clients open their sign-in prompt on body code 499; a 404 reads as a broken layer.
        using var client = _fixture.App.CreateClient();

        var code = await GetErrorCodeAsync(client, path);

        code.Should().Be(499);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_AnonymousCallerOnPrivateServiceTile_AnswersUnauthorizedProblem()
    {
        using var client = _fixture.App.CreateClient();

        await AssertProblemErrorAsync(
            client,
            "/rest/services/vts-private/VectorTileServer/tile/1/0/0.pbf",
            HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_SignedInCallerOnServiceWithoutLayers_AnswersNotFound()
    {
        using var client = _fixture.App.CreateAdminClient();

        var code = await GetErrorCodeAsync(client, "/rest/services/vts-empty/VectorTileServer/resources/styles/root.json");

        code.Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_SignedInCallerOnServiceWithoutLayersTile_AnswersNotFoundProblem()
    {
        using var client = _fixture.App.CreateAdminClient();

        await AssertProblemErrorAsync(
            client,
            "/rest/services/vts-empty/VectorTileServer/tile/1/0/0.pbf",
            HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    public async Task VectorTileServer_ServiceWithOneRefusedLayer_StyleAndTileCarryTheOtherLayer()
    {
        using var client = _fixture.App.CreateAdminClient();

        var styleName = await GetRootStyleNameAsync(client, "vts-one-refused");
        var tile = await GetTileAsync(client, "vts-one-refused");

        styleName.Should().Be("res-mixed-feature-style");
        tile.Should().Equal(TileBytes(MixedFeatureStorageId));
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    public async Task VectorTileServer_ServiceWithOnlyARefusedLayer_AnswersForbidden()
    {
        using var client = _fixture.App.CreateAdminClient();

        await AssertProblemErrorAsync(
            client, "/rest/services/vts-all-refused/VectorTileServer/tile/1/0/0.pbf", HttpStatusCode.Forbidden);
        (await GetErrorCodeAsync(client, "/rest/services/vts-all-refused/VectorTileServer/resources/styles/root.json"))
            .Should().Be(403);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf")]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    public async Task VectorTileServer_ServiceWithTwoReadableLayersAndOneRefused_StyleAndTileCarryTheReadableLayers()
    {
        using var client = _fixture.App.CreateAdminClient();

        var sourceLayers = await GetStyleSourceLayersAsync(client, "vts-two-of-three");
        var tile = await GetTileAsync(client, "vts-two-of-three");

        sourceLayers.Should().Equal("mixed-feature-layer", "mixed-vector-layer");
        tile.Should().Equal(
            NamedLayerBytes("mixed-feature-layer", MixedFeatureStorageId).Concat(NamedLayerBytes("mixed-vector-layer", MixedVectorStorageId)).ToArray());
    }

    [IntegrationTheory]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}")]
    [InlineData("vts-refused-unstyled")]
    [InlineData("vts-refused-unstyled-pair")]
    public async Task VectorTileServer_RefusedLayersWithoutASavedStyle_StyleAnswersForbidden(string serviceName)
    {
        using var client = _fixture.App.CreateAdminClient();

        using var response = await client.GetAsync($"/rest/services/{serviceName}/VectorTileServer/resources/styles/root.json");

        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotContain("unstyled-layer").And.NotContain("unstyled-second-layer");
        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(403);
    }

    private static async Task AssertProblemErrorAsync(HttpClient client, string path, HttpStatusCode expectedStatus)
    {
        using var response = await client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expectedStatus, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("status").GetInt32().Should().Be((int)expectedStatus);
    }

    private static async Task<int> GetErrorCodeAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        return document.RootElement.GetProperty("error").GetProperty("code").GetInt32();
    }

    private static async Task<string?> GetRootStyleNameAsync(HttpClient client, string serviceName)
    {
        var response = await client.GetAsync(
            $"/rest/services/{serviceName}/VectorTileServer/resources/styles/root.json");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var style = JsonDocument.Parse(content);
        var tiles = style.RootElement.GetProperty("sources").GetProperty("esri").GetProperty("tiles");
        tiles.EnumerateArray().Should().ContainSingle()
            .Which.GetString().Should().EndWith($"/rest/services/{serviceName}/VectorTileServer/tile/{{z}}/{{y}}/{{x}}.pbf");
        return style.RootElement.GetProperty("name").GetString();
    }

    private static async Task<byte[]> GetTileAsync(HttpClient client, string serviceName)
    {
        var response = await client.GetAsync($"/rest/services/{serviceName}/VectorTileServer/tile/1/0/0.pbf");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<string[]> GetStyleSourceLayersAsync(HttpClient client, string serviceName)
    {
        var response = await client.GetAsync(
            $"/rest/services/{serviceName}/VectorTileServer/resources/styles/root.json");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var style = JsonDocument.Parse(content);
        var layers = style.RootElement.GetProperty("layers").EnumerateArray().ToArray();
        layers.Should().OnlyContain(layer => layer.GetProperty("source").GetString() == "esri");
        return [.. layers.Select(static layer => layer.GetProperty("source-layer").GetString()!).Distinct()];
    }

    // A one-layer tile whose layer carries only its extent, set to the storage layer id so each layer is recognisable.
    private static byte[] TileBytes(int storageLayerId) => [0x1A, 0x02, 0x28, (byte)storageLayerId];

    private static byte[] NamedLayerBytes(string name, int storageLayerId)
    {
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        byte[] layer = [0x0A, (byte)nameBytes.Length, .. nameBytes, 0x28, (byte)storageLayerId];
        return [0x1A, (byte)layer.Length, .. layer];
    }

    public sealed class Fixture : IAsyncLifetime
    {
        public WebAppFixture App { get; }

        public Fixture()
        {
            var tileProvider = Substitute.For<ITileProvider>();
            foreach (var storageLayerId in new[]
                     {
                         MixedFeatureStorageId, MixedVectorStorageId, RestrictedOpenStorageId, RestrictedPrivateStorageId
                     })
            {
                tileProvider.GetMvtTileAsync(
                        Arg.Is(storageLayerId), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<FeatureQuery?>(),
                        Arg.Any<TileOptions>(), Arg.Any<TileLimits>(), Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
                    .Returns(TileBytes(storageLayerId));
            }

            var styleProjection = Substitute.For<IOgcStyleProjection>();
            styleProjection.GetAssociatedStylesheetAsync(
                    Arg.Any<string>(), Arg.Any<string>(), OgcStyleEncoding.GlStyle, Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var styleId = (string)call[1];
                    if (((string)call[0]).StartsWith(RefusedUnstyledResourceId, StringComparison.Ordinal))
                    {
                        return null;
                    }

                    var json = JsonSerializer.Serialize(new
                    {
                        version = 8,
                        name = $"{styleId}-style",
                        sources = new { },
                        layers = Array.Empty<object>()
                    });
                    return new OgcStylesheet(json, "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle);
                });

            var graphProvider = BuildGraphProvider();
            App = new WebAppFixture()
                // Displace the development-authentication bypass so a credential-less client is
                // genuinely anonymous; the admin client still authenticates with X-API-Key.
                .ConfigureWebHost(builder =>
                {
                    builder.UseSetting("HONUA_DEV_AUTH", "false");
                    builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                })
                .ReplaceService<ITileProvider>(tileProvider)
                .ReplaceService<IOgcStyleProjection>(styleProjection)
                .ReplaceService<IFieldMaskSource>(new RefusingFieldMaskSource())
                .ConfigureServices(services =>
                {
                    services.RemoveAll<IMetadataV2GraphProvider>();
                    services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
                });
        }

        public Task InitializeAsync() => App.InitializeAsync();

        public Task DisposeAsync() => App.DisposeAsync();

        private static TestMetadataV2GraphBuilder AddRefusedLayerServices(TestMetadataV2GraphBuilder graph, AccessPolicy openPolicy)
            => graph
                .AddResource(RefusedResourceId, "refused-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-refused", RefusedResourceId, "features", storageLayerId: MixedVectorStorageId)
                .AddService("svc-vts-one-refused", "vts-one-refused", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication(
                    "pub-one-refused-open", "svc-vts-one-refused", "res-mixed-feature",
                    layerIndex: 0)
                .AddPublication(
                    "pub-one-refused", "svc-vts-one-refused", RefusedResourceId,
                    layerIndex: 1, publicationType: MetadataV2LayerType.EsriVectorTileLayer)
                .AddService("svc-vts-all-refused", "vts-all-refused", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication(
                    "pub-all-refused", "svc-vts-all-refused", RefusedResourceId,
                    layerIndex: 0)
                .AddService("svc-vts-two-of-three", "vts-two-of-three", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication("pub-three-feature", "svc-vts-two-of-three", "res-mixed-feature", layerIndex: 0)
                .AddPublication("pub-three-refused", "svc-vts-two-of-three", RefusedResourceId, layerIndex: 1)
                .AddPublication("pub-three-vector", "svc-vts-two-of-three", "res-mixed-vector", layerIndex: 2);

        private static TestMetadataV2GraphBuilder AddRefusedUnstyledServices(TestMetadataV2GraphBuilder graph, AccessPolicy openPolicy)
            => graph
                .AddResource(RefusedUnstyledResourceId, "unstyled-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-unstyled", RefusedUnstyledResourceId, "features", storageLayerId: MixedFeatureStorageId)
                .AddResource(RefusedUnstyledSecondResourceId, "unstyled-second-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-unstyled-second", RefusedUnstyledSecondResourceId, "features", storageLayerId: MixedVectorStorageId)
                .AddService("svc-vts-refused-unstyled", "vts-refused-unstyled", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication("pub-unstyled-only", "svc-vts-refused-unstyled", RefusedUnstyledResourceId, layerIndex: 0)
                .AddService("svc-vts-refused-unstyled-pair", "vts-refused-unstyled-pair", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication("pub-unstyled-first", "svc-vts-refused-unstyled-pair", RefusedUnstyledResourceId, layerIndex: 0)
                .AddPublication("pub-unstyled-second", "svc-vts-refused-unstyled-pair", RefusedUnstyledSecondResourceId, layerIndex: 1);

        private static TestMetadataV2GraphProvider BuildGraphProvider()
        {
            var openPolicy = new AccessPolicy { AllowAnonymous = true };
            var privatePolicy = new AccessPolicy { AllowAnonymous = false };

            return AddRefusedUnstyledServices(AddRefusedLayerServices(new TestMetadataV2GraphBuilder(), openPolicy), openPolicy)
                .AddResource("res-mixed-feature", "mixed-feature-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-mixed-feature", "res-mixed-feature", "features", storageLayerId: MixedFeatureStorageId)
                .AddResource("res-mixed-vector", "mixed-vector-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-mixed-vector", "res-mixed-vector", "features", storageLayerId: MixedVectorStorageId)
                .AddService("svc-vts-mixed", "vts-mixed", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication(
                    "pub-mixed-feature", "svc-vts-mixed", "res-mixed-feature",
                    layerIndex: 0, publicationType: MetadataV2LayerType.EsriFeatureLayer, isPrimary: true)
                .AddPublication(
                    "pub-mixed-vector", "svc-vts-mixed", "res-mixed-vector",
                    layerIndex: 1, publicationType: MetadataV2LayerType.EsriVectorTileLayer)
                .AddResource("res-restricted-open", "restricted-open-layer", accessPolicy: openPolicy)
                .AddStorageBinding("binding-restricted-open", "res-restricted-open", "features", storageLayerId: RestrictedOpenStorageId)
                .AddResource("res-restricted-private", "restricted-private-layer", accessPolicy: privatePolicy)
                .AddStorageBinding("binding-restricted-private", "res-restricted-private", "features", storageLayerId: RestrictedPrivateStorageId)
                .AddService("svc-vts-restricted", "vts-restricted", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .AddPublication(
                    "pub-restricted-open", "svc-vts-restricted", "res-restricted-open",
                    layerIndex: 0, publicationType: MetadataV2LayerType.EsriFeatureLayer, isPrimary: true)
                .AddPublication(
                    "pub-restricted-private", "svc-vts-restricted", "res-restricted-private",
                    layerIndex: 1, publicationType: MetadataV2LayerType.EsriVectorTileLayer)
                .AddResource("res-private-only", "private-only-layer", accessPolicy: privatePolicy)
                .AddStorageBinding("binding-private-only", "res-private-only", "features", storageLayerId: RestrictedPrivateStorageId)
                .AddService("svc-vts-private", "vts-private", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: privatePolicy)
                .AddPublication(
                    "pub-private-only", "svc-vts-private", "res-private-only",
                    layerIndex: 0, publicationType: MetadataV2LayerType.EsriVectorTileLayer)
                .AddService("svc-vts-empty", "vts-empty", protocols: [ServiceProtocols.VectorTileServer], accessPolicy: openPolicy)
                .BuildProvider();
        }
    }

    private sealed class RefusingFieldMaskSource : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => resource.Metadata.Id.StartsWith(RefusedResourceId, StringComparison.Ordinal)
                ? throw new ResourceAccessDeniedException()
                : Task.FromResult(ImmutableArray<string>.Empty);
    }
}
