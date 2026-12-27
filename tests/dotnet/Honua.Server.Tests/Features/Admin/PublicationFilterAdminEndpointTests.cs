// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class PublicationFilterAdminEndpointTests
{
    private const string AdminPassword = "pub-filter-admin-bootstrap-key";
    private const string BasePath = "/api/v1/admin/metadata/published-layers";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    public async Task PublicationFilter_AnonymousCaller_ReturnsUnauthorized()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();

        using var getResponse = await fixture.Client.GetAsync($"{BasePath}/pub-roads/filter");
        using var putResponse = await fixture.Client.PutAsJsonAsync(
            $"{BasePath}/pub-roads/filter",
            new { permanentFilter = new { expression = "status = 'active'", language = "geoservices-sql" } });

        getResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        putResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    public async Task GetPublicationFilter_UnknownPublication_ReturnsNotFound()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var response = await client.GetAsync($"{BasePath}/pub-does-not-exist/filter");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("not a valid expression ===", "geoservices-sql")]
    [InlineData("status = 'active'", "unknown-lang")]
    [InlineData("   ", "geoservices-sql")]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    public async Task PutPublicationFilter_InvalidPayload_ReturnsBadRequest(string expression, string language)
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var response = await client.PutAsJsonAsync(
            $"{BasePath}/pub-roads/filter",
            new { permanentFilter = new { expression, language } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    public async Task PutPublicationFilter_RasterDataset_ReturnsBadRequest()
    {
        await using var fixture = CreateHost(MetadataV2ObjectType.RasterDataset);
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var setResponse = await client.PutAsJsonAsync(
            $"{BasePath}/pub-roads/filter",
            new { permanentFilter = new { expression = "objectid = 1", language = "geoservices-sql" } });
        using var clearResponse = await client.PutAsJsonAsync(
            $"{BasePath}/pub-roads/filter",
            new { permanentFilter = (object?)null });

        setResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        clearResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    public async Task PutGetAndClearPublicationFilter_TwoPublicationsSameDataset_IsolatesFilters()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        await PutAndAssertFilterAsync(client, "pub-roads", ("status = 'open'", "geoservices-sql", MetadataV2PermanentFilterLanguages.GeoServicesSql));
        await PutAndAssertFilterAsync(client, "pub-bridges", ("status = 'closed'", "cql2-text", MetadataV2PermanentFilterLanguages.Cql2Text));
        await GetAndAssertFilterAsync(client, "pub-roads", "status = 'open'");
        await ClearAndAssertNullAsync(client, "pub-roads");
        await GetAndAssertFilterAsync(client, "pub-bridges", "status = 'closed'");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PutPublicationFilter_FeatureServerQuery_EnforcesPublicationFilterOnReturnedRows()
    {
        await using var fixture = new WebAppFixture();
        await fixture.InitializeAsync();
        var adminClient = fixture.CreateAdminClient();
        var anonymousClient = fixture.CreateClient();
        var layerPath = $"{BasePath}/{Uri.EscapeDataString(await FindTestFeatureLayerIdAsync(fixture))}/filter";
        var queryPath = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&outFields=*&returnGeometry=false&f=json";

        var baselineCount = await QueryFeatureCountAsync(anonymousClient, queryPath);
        baselineCount.Should().BeGreaterThan(3);

        try
        {
            using var setResponse = await adminClient.PutAsJsonAsync(
                layerPath,
                new { permanentFilter = new { expression = "category = 'test'", language = "geoservices-sql" } });
            setResponse.StatusCode.Should().Be(HttpStatusCode.OK, await setResponse.Content.ReadAsStringAsync());

            await AssertFilteredFeaturesAsync(anonymousClient, queryPath, ("attributes", "test"));
        }
        finally
        {
            using var clear = await adminClient.PutAsJsonAsync(layerPath, new { permanentFilter = (object?)null });
            clear.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await QueryFeatureCountAsync(anonymousClient, queryPath)).Should().Be(baselineCount);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/published-layers/{layerId}/filter")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PutPublicationFilter_OgcFeaturesItems_EnforcesPublicationFilterOnReturnedRows()
    {
        await using var fixture = new WebAppFixture();
        await fixture.InitializeAsync();
        var adminClient = fixture.CreateAdminClient();
        var anonymousClient = fixture.CreateClient();
        var publicationId = await FindOgcCollectionAsync(fixture);
        var layerPath = $"{BasePath}/{Uri.EscapeDataString(publicationId)}/filter";
        var collectionPath = $"/ogc/features/collections/{Uri.EscapeDataString(publicationId)}/items";
        var itemsPath = $"{collectionPath}?limit=100";
        var (baselineCount, excludedId) = await ReadUnfilteredItemsAsync(anonymousClient, itemsPath);
        var itemPath = $"{collectionPath}/{Uri.EscapeDataString(excludedId)}";
        baselineCount.Should().BeGreaterThan(3);

        try
        {
            using var setResponse = await adminClient.PutAsJsonAsync(
                layerPath,
                new { permanentFilter = new { expression = "category = 'test'", language = "geoservices-sql" } });
            setResponse.StatusCode.Should().Be(HttpStatusCode.OK, await setResponse.Content.ReadAsStringAsync());

            await AssertFilteredFeaturesAsync(anonymousClient, itemsPath, ("properties", "test"));
            using var excluded = await anonymousClient.GetAsync(itemPath);
            excluded.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            using var clear = await adminClient.PutAsJsonAsync(layerPath, new { permanentFilter = (object?)null });
            clear.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await QueryFeatureCountAsync(anonymousClient, itemsPath)).Should().Be(baselineCount);
        using var restored = await anonymousClient.GetAsync(itemPath);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<(int Count, string ExcludedId)> ReadUnfilteredItemsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = doc.RootElement.GetProperty("features");
        var excluded = features.EnumerateArray().First(feature =>
            feature.GetProperty("properties").TryGetProperty("category", out var value) && value.GetString() != "test");
        return (features.GetArrayLength(), excluded.GetProperty("id").ToString());
    }

    private static async Task PutAndAssertFilterAsync(
        HttpClient client, string layerId, (string Expression, string Language, string ExpectedLanguage) filter)
    {
        using var response = await client.PutAsJsonAsync(
            $"{BasePath}/{layerId}/filter",
            new { permanentFilter = new { expression = filter.Expression, language = filter.Language } });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var saved = doc.RootElement.GetProperty("data").GetProperty("permanentFilter");
        saved.GetProperty("expression").GetString().Should().Be(filter.Expression);
        saved.GetProperty("language").GetString().Should().Be(filter.ExpectedLanguage);
    }

    private static async Task GetAndAssertFilterAsync(HttpClient client, string layerId, string expectedExpression)
    {
        using var response = await client.GetAsync($"{BasePath}/{layerId}/filter");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("data").GetProperty("permanentFilter").GetProperty("expression").GetString()
            .Should().Be(expectedExpression);
    }

    private static async Task ClearAndAssertNullAsync(HttpClient client, string layerId)
    {
        using var response = await client.PutAsJsonAsync(
            $"{BasePath}/{layerId}/filter",
            new { permanentFilter = (object?)null });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("data").GetProperty("permanentFilter").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static async Task<string> FindTestFeatureLayerIdAsync(WebAppFixture fixture)
    {
        var snapshot = await fixture.Services.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(CancellationToken.None);
        return snapshot.Graph.Publications.First(p =>
            string.Equals(p.ServiceId, $"svc-{WebAppFixture.TestServiceId}-feature", StringComparison.Ordinal)
            && snapshot.ResolveStorageLayerId(p) == WebAppFixture.TestLayerId).Metadata.Id;
    }

    private static async Task<string> FindOgcCollectionAsync(WebAppFixture fixture)
    {
        var snapshot = await fixture.Services.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(CancellationToken.None);
        return snapshot.Graph.Publications.First(p =>
            snapshot.ResolveStorageLayerId(p) == WebAppFixture.TestLayerId
            && snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var svc)
            && MetadataV2ServiceProtocols.IsProtocolEnabled(svc, p, MetadataV2ServiceProtocols.OgcFeatures)).Metadata.Id;
    }

    private static async Task<int> QueryFeatureCountAsync(HttpClient client, string queryPath)
    {
        using var response = await client.GetAsync(queryPath);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("features").GetArrayLength();
    }

    private static async Task AssertFilteredFeaturesAsync(
        HttpClient client, string queryPath, (string Container, string Category) expected)
    {
        using var response = await client.GetAsync(queryPath);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var features = doc.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().HaveCount(3);
        features.Select(f => f.GetProperty(expected.Container).GetProperty("category").GetString())
            .Should().OnlyContain(c => c == expected.Category);
    }

    private static WebAppFixture CreateHost(MetadataV2ObjectType resourceType = MetadataV2ObjectType.FeatureDataset)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-infra", "infra", protocols: [MetadataV2ServiceProtocols.FeatureServer],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("res-assets", "assets",
                resourceType,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-assets", "res-assets", "assets", storageLayerId: 1)
            .AddPublication("pub-roads", "svc-infra", "res-assets", layerIndex: 0, storageBindingId: "bind-assets",
                publicationType: MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-bridges", "svc-infra", "res-assets", layerIndex: 1, storageBindingId: "bind-assets",
                publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
        var store = new InMemoryMetadataV2GraphStore(graph);

        return new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ReplaceService<IMetadataV2GraphProvider>(store)
            .ReplaceService<IMetadataV2GraphStore>(store);
    }

    private sealed class InMemoryMetadataV2GraphStore(MetadataV2Graph initial) : IMetadataV2GraphStore
    {
        private readonly Lock _gate = new();
        private MetadataV2GraphSnapshot _snapshot = new(initial, "etag-1", DateTimeOffset.UtcNow);
        private int _version = 1;

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return ValueTask.FromResult(_snapshot);
            }
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (expectedEtag is not null && !string.Equals(expectedEtag, _snapshot.Etag, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("etag mismatch");
                }

                _version++;
                _snapshot = new MetadataV2GraphSnapshot(graph, $"etag-{_version}", DateTimeOffset.UtcNow);
                return Task.FromResult(_snapshot);
            }
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
