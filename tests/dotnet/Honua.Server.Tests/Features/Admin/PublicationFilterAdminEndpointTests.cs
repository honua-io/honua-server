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

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/publications/{publicationId}/filter")]
    [Endpoint("PUT /api/v1/admin/metadata/publications/{publicationId}/filter")]
    public async Task PublicationFilter_AnonymousCaller_ReturnsUnauthorized()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();

        using var getResponse = await fixture.Client.GetAsync("/api/v1/admin/metadata/publications/pub-roads/filter");
        using var putResponse = await fixture.Client.PutAsJsonAsync(
            "/api/v1/admin/metadata/publications/pub-roads/filter",
            new { permanentFilter = new { expression = "status = 'active'", language = "arcgis-sql" } });

        getResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        putResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/publications/{publicationId}/filter")]
    public async Task GetPublicationFilter_UnknownPublication_ReturnsNotFound()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var response = await client.GetAsync("/api/v1/admin/metadata/publications/pub-does-not-exist/filter");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("not a valid expression ===", "arcgis-sql")]
    [InlineData("status = 'active'", "unknown-lang")]
    [InlineData("   ", "arcgis-sql")]
    [Endpoint("PUT /api/v1/admin/metadata/publications/{publicationId}/filter")]
    public async Task PutPublicationFilter_InvalidPayload_ReturnsBadRequest(string expression, string language)
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var response = await client.PutAsJsonAsync(
            "/api/v1/admin/metadata/publications/pub-roads/filter",
            new { permanentFilter = new { expression, language } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/publications/{publicationId}/filter")]
    [Endpoint("PUT /api/v1/admin/metadata/publications/{publicationId}/filter")]
    public async Task PutGetAndClearPublicationFilter_TwoPublicationsSameDataset_IsolatesFilters()
    {
        await using var fixture = CreateHost();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using (var setRoads = await client.PutAsJsonAsync(
            "/api/v1/admin/metadata/publications/pub-roads/filter",
            new { permanentFilter = new { expression = "status = 'open'", language = "arcgis-sql" } }))
        {
            var body = await setRoads.Content.ReadAsStringAsync();
            setRoads.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("data").GetProperty("permanentFilter").GetProperty("expression").GetString()
                .Should().Be("status = 'open'");
        }

        using (var setBridges = await client.PutAsJsonAsync(
            "/api/v1/admin/metadata/publications/pub-bridges/filter",
            new { permanentFilter = new { expression = "status = 'closed'", language = "cql2-text" } }))
        {
            var body = await setBridges.Content.ReadAsStringAsync();
            setBridges.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("data").GetProperty("permanentFilter").GetProperty("language").GetString()
                .Should().Be("cql2-text");
        }

        using (var getRoads = await client.GetAsync("/api/v1/admin/metadata/publications/pub-roads/filter"))
        {
            var body = await getRoads.Content.ReadAsStringAsync();
            getRoads.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("data").GetProperty("permanentFilter").GetProperty("expression").GetString()
                .Should().Be("status = 'open'");
        }

        using (var clearRoads = await client.PutAsJsonAsync(
            "/api/v1/admin/metadata/publications/pub-roads/filter",
            new { permanentFilter = (object?)null }))
        {
            clearRoads.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await clearRoads.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("data").GetProperty("permanentFilter").ValueKind
                .Should().Be(JsonValueKind.Null);
        }

        using (var getBridges = await client.GetAsync("/api/v1/admin/metadata/publications/pub-bridges/filter"))
        {
            getBridges.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await getBridges.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("data").GetProperty("permanentFilter").GetProperty("expression").GetString()
                .Should().Be("status = 'closed'");
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/publications/{publicationId}/filter")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PutPublicationFilter_FeatureServerQuery_EnforcesPublicationFilterOnReturnedRows()
    {
        await using var fixture = new WebAppFixture();
        await fixture.InitializeAsync();
        var adminClient = fixture.CreateAdminClient();
        var anonymousClient = fixture.CreateClient();
        var graphProvider = fixture.Services.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(CancellationToken.None);
        var publication = snapshot.Graph.Publications.First(p =>
            p.PublicationType == MetadataV2LayerType.EsriFeatureLayer
            && snapshot.ResolveStorageLayerId(p) == WebAppFixture.TestLayerId
            && snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var svc)
            && string.Equals(svc.Metadata.Name, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase));
        var publicationPath = $"/api/v1/admin/metadata/publications/{Uri.EscapeDataString(publication.Metadata.Id)}/filter";
        var queryPath = $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&outFields=*&returnGeometry=false&f=json";

        using var baselineResponse = await anonymousClient.GetAsync(queryPath);
        baselineResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var baselineDoc = JsonDocument.Parse(await baselineResponse.Content.ReadAsStringAsync());
        var baselineCount = baselineDoc.RootElement.GetProperty("features").GetArrayLength();
        baselineCount.Should().BeGreaterThan(3);

        try
        {
            using var setResponse = await adminClient.PutAsJsonAsync(
                publicationPath,
                new { permanentFilter = new { expression = "category = 'test'", language = "arcgis-sql" } });
            setResponse.StatusCode.Should().Be(HttpStatusCode.OK, await setResponse.Content.ReadAsStringAsync());

            using var filteredResponse = await anonymousClient.GetAsync(queryPath);
            var filteredBody = await filteredResponse.Content.ReadAsStringAsync();
            filteredResponse.StatusCode.Should().Be(HttpStatusCode.OK, filteredBody);
            using var filteredDoc = JsonDocument.Parse(filteredBody);
            var features = filteredDoc.RootElement.GetProperty("features").EnumerateArray().ToArray();
            features.Should().HaveCount(3);
            features.Select(f => f.GetProperty("attributes").GetProperty("category").GetString())
                .Should().OnlyContain(c => c == "test");
        }
        finally
        {
            using var clear = await adminClient.PutAsJsonAsync(publicationPath, new { permanentFilter = (object?)null });
            clear.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var restoredResponse = await anonymousClient.GetAsync(queryPath);
        restoredResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var restoredDoc = JsonDocument.Parse(await restoredResponse.Content.ReadAsStringAsync());
        restoredDoc.RootElement.GetProperty("features").GetArrayLength().Should().Be(baselineCount);
    }

    private static WebAppFixture CreateHost()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-infra", "infra", protocols: [MetadataV2ServiceProtocols.FeatureServer],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("res-assets", "assets",
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-assets", "res-assets", "assets", storageLayerId: 1)
            .AddPublication("pub-roads", "svc-infra", "res-assets", layerIndex: 0, storageBindingId: "bind-assets",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-bridges", "svc-infra", "res-assets", layerIndex: 1, storageBindingId: "bind-assets",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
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
