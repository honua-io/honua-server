// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Create)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceName}/MapServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    public async Task ApplyEdits_FarAwayFeature_EveryProtocolServesTheWidenedExtent()
    {
        await PublishEditableCopyAsync();

        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");

        var served = await RefreshAndReadServedExtentsAsync();
        served.Should().OnlyContain(extent => extent.Covers(10, 20), DescribeExtents(served));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Create)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    public async Task OgcCreateItem_FarAwayFeature_EveryProtocolServesTheWidenedExtent()
    {
        await PublishEditableCopyAsync();
        using var body = new StringContent(
            """{"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"name":"Far","population":1}}""",
            Encoding.UTF8, "application/geo+json");

        using var created = await _client.PostAsync($"/ogc/features/collections/{_layerId}/items", body);

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var served = await RefreshAndReadServedExtentsAsync();
        served.Should().OnlyContain(extent => extent.Covers(10, 20), DescribeExtents(served));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Delete)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task ApplyEdits_DeletingTheSeedFeature_ShrinksTheServedExtent()
    {
        await PublishEditableCopyAsync();
        var seedId = await ReadOnlyObjectIdAsync();
        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        await RefreshAndReadServedExtentsAsync();

        await DeleteFeatureAsync(seedId);

        var served = await RefreshAndReadServedExtentsAsync();
        served.Should().OnlyContain(extent => !extent.Covers(1, 1), DescribeExtents(served));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_OnTenantOwnedService_WidensItsCatalogExtent()
    {
        await PublishEditableCopyAsync();
        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        await SaveMetadataGraphAsync(graph with
        {
            Revision = graph.Revision + 1,
            Services = graph.Services.Select(candidate => candidate.Metadata.Name == _serviceName
                ? candidate with { Metadata = candidate.Metadata with { Tenant = "foreign" } } : candidate).ToArray()
        });

        await RunEditedExtentPassAsync();

        CatalogResourceExtent().Covers(10, 20).Should().BeTrue("the edit pass refreshes layers of every tenant");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_OnLayerWithoutServiceLink_WidensItsCatalogExtent()
    {
        await PublishEditableCopyAsync();
        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        await using (var unlink = connection.CreateCommand())
        {
            unlink.CommandText = "DELETE FROM honua.service_layers WHERE layer_id = @layerId";
            unlink.Parameters.AddWithValue("layerId", _layerId!.Value);
            (await unlink.ExecuteNonQueryAsync()).Should().BePositive();
        }

        await RunEditedExtentPassAsync();

        CatalogResourceExtent().Covers(10, 20).Should().BeTrue("a layer served without a service link still serves its extent");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_InsideCurrentExtent_RefreshOnceAsyncNeverSendsFullCdnFlush()
    {
        var cdn = new RecordingCdnInvalidator();
        await using var cdnHost = new WebAppFixture()
            .UsePrivateDatabase()
            .ReplaceService<ICdnInvalidator>(cdn);
        await cdnHost.InitializeAsync();
        using var adminClient = cdnHost.CreateAdminClient();
        var serviceName = await PublishEditableCdnServiceAsync(cdnHost, adminClient);

        // Establish a wider extent [1,1..10,20] before recording edits inside it.
        await PostFeatureEditAsync(adminClient, serviceName, """{"attributes":{"name":"Corner","population":1},"geometry":{"x":10,"y":20}}""");
        await RunEditedExtentPassOnAsync(cdnHost);
        cdn.Clear();

        await PostFeatureEditAsync(adminClient, serviceName, """{"attributes":{"name":"Inside","population":2},"geometry":{"x":5,"y":5}}""");
        await RunEditedExtentPassOnAsync(cdnHost);
        await RunEditedExtentPassOnAsync(cdnHost);

        cdn.Submissions.Should().NotContain(batch => batch.Contains("/*", StringComparer.Ordinal),
            "edited-layer extent refresh must never emit an administrative full CDN flush");
        cdn.Submissions.Count.Should().BeLessThanOrEqualTo(1,
            "an edit inside the existing extent and repeated refresh passes must send at most one targeted purge per coalescing window");

        // A widening edit still refreshes without sending /* or bypassing the coalescing window.
        await PostFeatureEditAsync(adminClient, serviceName, """{"attributes":{"name":"Outside","population":3},"geometry":{"x":25,"y":30}}""");
        await RunEditedExtentPassOnAsync(cdnHost);

        cdn.Submissions.Should().NotContain(batch => batch.Contains("/*", StringComparer.Ordinal));
        cdn.Submissions.Count.Should().BeLessThanOrEqualTo(1);
    }

    private static async Task<string> PublishEditableCdnServiceAsync(WebAppFixture host, HttpClient adminClient)
    {
        var tableName = $"cdn_points_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(host.Postgres.ConnectionString))
        {
            await connection.OpenAsync();
            const string createTemplate = "CREATE TABLE public.\"{0}\" (id SERIAL PRIMARY KEY, name TEXT NOT NULL, population INTEGER NOT NULL, geom geometry(Point, 4326) NOT NULL); INSERT INTO public.\"{0}\" (name, population, geom) VALUES ('Seed', 1, ST_SetSRID(ST_MakePoint(1, 1), 4326));";
            await using var cmd = new NpgsqlCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, createTemplate, tableName), connection);
            await cmd.ExecuteNonQueryAsync();
        }

        var connectionId = (await host.GetTestSecureConnectionIdAsync())!.Value;
        var serviceName = $"cdn_{Guid.NewGuid():N}";
        using var publishResponse = await adminClient.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers",
            new PublishLayerRequest
            {
                Schema = "public",
                Table = tableName,
                LayerName = $"Cdn {serviceName}",
                ServiceName = serviceName,
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNamePopulationFields,
                CreateEditableCopy = true
            });
        publishResponse.StatusCode.Should().Be(HttpStatusCode.Created, await publishResponse.Content.ReadAsStringAsync());
        return serviceName;
    }

    private static async Task PostFeatureEditAsync(HttpClient client, string serviceName, string feature)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["adds"] = $"[{feature}]" });
        using var response = await client.PostAsync($"/rest/services/{serviceName}/FeatureServer/0/applyEdits", form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("addResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(body);
    }

    private static async Task RunEditedExtentPassOnAsync(WebAppFixture host)
    {
        _ = new SchemaContext { CurrentSchema = host.CurrentSchema };
        using var pass = ActivatorUtilities.CreateInstance<EditedLayerExtentRefreshService>(host.Services);
        await pass.RefreshOnceAsync(CancellationToken.None);
    }

    private sealed class RecordingCdnInvalidator : ICdnInvalidator
    {
        private readonly ConcurrentQueue<string[]> _submissions = new();

        public IReadOnlyList<string[]> Submissions => [.. _submissions];

        public void Clear() => _submissions.Clear();

        public Task<CdnInvalidationResult> InvalidateAsync(
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default)
        {
            _submissions.Enqueue([.. paths]);
            return Task.FromResult(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "inv-test"));
        }
    }

    private ServedExtent CatalogResourceExtent()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var binding = graph.StorageBindings.Single(candidate => candidate.StorageLayerId == _layerId);
        var bbox = graph.Resources.Single(resource => resource.Metadata.Id == binding.ResourceId).Spatial!.Bbox!;
        return new ServedExtent("Catalog resource", [bbox.West, bbox.South, bbox.East, bbox.North]);
    }

    private async Task PublishEditableCopyAsync(string[]? fields = null)
    {
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Collected {_serviceName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = fields ?? _idNamePopulationFields,
            CreateEditableCopy = true
        }));
    }

    private async Task<long> AddFeatureAsync(string feature)
    {
        var result = await ApplyEditsAsync("adds", $"[{feature}]");
        var added = result.GetProperty("addResults")[0];
        added.GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
        return added.GetProperty("objectId").GetInt64();
    }

    private async Task<long> ReadOnlyObjectIdAsync()
    {
        var query = await ReadJsonAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?f=json&where=1%3D1&returnIdsOnly=true");
        return query.GetProperty("objectIds").EnumerateArray().Single().GetInt64();
    }

    private async Task DeleteFeatureAsync(long objectId)
    {
        var result = await ApplyEditsAsync("deletes", objectId.ToString(CultureInfo.InvariantCulture));
        result.GetProperty("deleteResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
    }

    private async Task<JsonElement> ApplyEditsAsync(string operation, string payload)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", [operation] = payload });
        using var response = await _client.PostAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/applyEdits", form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    // One edited-extent pass in this test's schema, then the extents every protocol serves.
    private async Task<IReadOnlyList<ServedExtent>> RefreshAndReadServedExtentsAsync()
    {
        await RunEditedExtentPassAsync();
        return await ReadServedExtentsAsync();
    }

    private async Task RunEditedExtentPassAsync()
    {
        _ = new SchemaContext { CurrentSchema = _fixture.CurrentSchema };
        using var pass = ActivatorUtilities.CreateInstance<EditedLayerExtentRefreshService>(_fixture.Services);
        await pass.RefreshOnceAsync(CancellationToken.None);
    }

    private async Task<IReadOnlyList<ServedExtent>> ReadServedExtentsAsync()
    {
        var featureLayer = await ReadJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        var featureService = await ReadJsonAsync($"/rest/services/{_serviceName}/FeatureServer?f=json");
        var mapLayer = await ReadJsonAsync($"/rest/services/{_serviceName}/MapServer/{_layerIndex}?f=json");
        var ogc = await ReadJsonAsync($"/ogc/features/collections/{_layerId}?f=json");
        var tileJson = await ReadJsonAsync($"/tiles/{_layerId}/tile.json");
        var stac = await ReadJsonAsync($"/stac/collections/{_layerId}");
        return
        [
            ServedExtent.FromEsri("FeatureServer layer", featureLayer, "extent"),
            ServedExtent.FromEsri("FeatureServer service", featureService, "fullExtent"),
            ServedExtent.FromEsri("MapServer layer", mapLayer, "extent"),
            ServedExtent.FromBbox("OGC collection", ogc.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0]),
            ServedExtent.FromBbox("TileJSON", tileJson.GetProperty("bounds")),
            ServedExtent.FromBbox("STAC collection", stac.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0]),
        ];
    }

    private async Task<JsonElement> ReadJsonAsync(string path)
    {
        using var document = await GetJsonAsync(path);
        return document.RootElement.Clone();
    }

    private static string DescribeExtents(IReadOnlyList<ServedExtent> extents)
        => string.Join("; ", extents.Select(extent => extent.ToString()));

    private sealed record ServedExtent(string Source, double[] Bounds)
    {
        // Web Mercator documents are compared in degrees, so 4326 and 3857 extents share one test.
        public bool Covers(double x, double y)
        {
            var (west, south) = ToDegrees(Bounds[0], Bounds[1]);
            var (east, north) = ToDegrees(Bounds[2], Bounds[3]);
            return west <= x + 1e-6 && east >= x - 1e-6 && south <= y + 1e-6 && north >= y - 1e-6;
        }

        public static ServedExtent FromEsri(string source, JsonElement document, string property)
        {
            var extent = document.GetProperty(property);
            return new ServedExtent(source,
            [
                extent.GetProperty("xmin").GetDouble(), extent.GetProperty("ymin").GetDouble(),
                extent.GetProperty("xmax").GetDouble(), extent.GetProperty("ymax").GetDouble(),
            ]);
        }

        public static ServedExtent FromBbox(string source, JsonElement bbox)
            => new(source, [.. bbox.EnumerateArray().Take(4).Select(value => value.GetDouble())]);

        public override string ToString()
            => $"{Source}=[{string.Join(",", Bounds.Select(value => value.ToString("0.######", CultureInfo.InvariantCulture)))}]";

        private static (double X, double Y) ToDegrees(double x, double y)
        {
            if (Math.Abs(x) <= 180 && Math.Abs(y) <= 90)
            {
                return (x, y);
            }

            const double earthRadius = 6378137;
            var longitude = x / earthRadius * 180 / Math.PI;
            var latitude = (2 * Math.Atan(Math.Exp(y / earthRadius)) - Math.PI / 2) * 180 / Math.PI;
            return (longitude, latitude);
        }
    }
}
