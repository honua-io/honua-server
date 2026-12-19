// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.SharedCaching;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
        await PublishEditableCopyAsync();

        // Establish a wider extent [1,1..10,20] before recording edits inside it.
        await AddFeatureAsync("""{"attributes":{"name":"Corner","population":1},"geometry":{"x":10,"y":20}}""");
        await RunEditedExtentPassAsync();

        var recorder = new RecordingCdnInvalidator();
        var invalidator = CreateRecordingCacheInvalidator(recorder);

        await AddFeatureAsync("""{"attributes":{"name":"Inside","population":2},"geometry":{"x":5,"y":5}}""");
        await RunEditedExtentPassWithCdnAsync(invalidator);
        await RunEditedExtentPassWithCdnAsync(invalidator);

        recorder.Submissions.Should().BeEmpty(
            "an edit inside the current extent does not change the served extent and must not purge the CDN");

        // A widening edit refreshes with targeted paths and never emits /*.
        await AddFeatureAsync("""{"attributes":{"name":"Outside","population":3},"geometry":{"x":25,"y":30}}""");
        await RunEditedExtentPassWithCdnAsync(invalidator);
        await RunEditedExtentPassWithCdnAsync(invalidator);

        recorder.Submissions.Should().ContainSingle(
            "a widening edit emits one targeted purge and subsequent idle passes emit none");
        recorder.Submissions[0].Should().NotContain("/*",
            "edited-layer extent refresh must never emit an administrative full CDN flush");
        recorder.Submissions[0].Should().Contain($"/tiles/{_layerId}/*",
            "the targeted purge must cover the widened layer");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Update)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceName}/MapServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /stac/collections/{collectionId}")]
    public async Task ApplyEdits_UpdatingOutermostFeatureInward_ShrinksTheServedExtent()
    {
        await PublishEditableCopyAsync();
        var farId = await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        var widened = await RefreshAndReadServedExtentsAsync();
        widened.Should().OnlyContain(extent => extent.Covers(10, 20), DescribeExtents(widened));

        await UpdateFeatureAsync(
            "{\"attributes\":{\"id\":" + farId.ToString(CultureInfo.InvariantCulture) + ",\"name\":\"Moved\",\"population\":2},\"geometry\":{\"x\":2,\"y\":3}}");

        var shrunk = await RefreshAndReadServedExtentsAsync();
        shrunk.Should().OnlyContain(extent => extent.Covers(2, 3) && !extent.Covers(10, 20), DescribeExtents(shrunk));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Delete)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task ApplyEdits_DeletingLastFeature_ClearsLayerAndServiceExtent()
    {
        await PublishEditableCopyAsync();
        var seedId = await ReadOnlyObjectIdAsync();

        await DeleteFeatureAsync(seedId);
        await RunEditedExtentPassAsync();

        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var binding = graph.StorageBindings.Single(candidate => candidate.StorageLayerId == _layerId);
        var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == binding.ResourceId);
        resource.Spatial?.Bbox.Should().BeNull("deleting the last feature leaves no data extent");

        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.extent IS NULL, s.service_extent IS NULL
            FROM honua.layers l
            INNER JOIN honua.service_layers sl ON sl.layer_id = l.layer_id
            INNER JOIN honua.services s ON s.service_name = sl.service_name
            WHERE l.layer_id = @layerId
            """;
        command.Parameters.AddWithValue("layerId", _layerId!.Value);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetBoolean(0).Should().BeTrue("honua.layers.extent must be cleared when empty");
        reader.GetBoolean(1).Should().BeTrue("honua.services.service_extent must be cleared when all layers are empty");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Create)]
    [Operation(Operations.GetMetadata)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /wfs")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    public async Task WfsTransaction_FarAwayFeature_EveryProtocolServesTheWidenedExtent()
    {
        await PublishEditableCopyAsync();
        var typeName = await GetAdvertisedWfsTypeNameAsync(_layerId!.Value);
        var prefix = ServicePrefix(typeName);
        var inserted = await PostWfsTransactionAsync(
            typeName,
            $"<wfs:Insert><{typeName}>"
            + $"<{prefix}:geom><gml:Point xmlns:gml=\"http://www.opengis.net/gml/3.2\" srsName=\"EPSG:4326\"><gml:pos>20 10</gml:pos></gml:Point></{prefix}:geom>"
            + WfsProperty(typeName, "name", "WfsFar")
            + "</" + typeName + "></wfs:Insert>");
        inserted.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");

        var served = await RefreshAndReadServedExtentsAsync();
        served.Should().OnlyContain(extent => extent.Covers(10, 20), DescribeExtents(served));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_OnTwoTenants_SinglePassWidensBothCatalogExtents()
    {
        await PublishEditableCopyAsync();
        var firstLayerId = _layerId!.Value;
        var firstService = _serviceName;
        await AddFeatureAsync("""{"attributes":{"name":"TenantAFar","population":1},"geometry":{"x":10,"y":20}}""");

        var secondService = $"svc_{Guid.NewGuid():N}";
        _retainedSourceServiceName = secondService;
        var secondTable = $"layer_{Guid.NewGuid():N}";
        var secondLayer = await PublishSecondTenantLayerAsync(secondService, secondTable);
        try
        {
            await AddFeatureToServiceAsync(
                secondService,
                secondLayer.ServiceLayerIndex,
                """[{"attributes":{"name":"TenantBFar","population":2},"geometry":{"x":30,"y":40}}]""");
            await AssignTenantsAsync(firstService, secondService);

            await RunEditedExtentPassAsync();

            var refreshed = _fixture.GetCurrentV2GraphSnapshot().Graph;
            CatalogResourceExtentFor(refreshed, firstLayerId).Covers(10, 20).Should().BeTrue();
            CatalogResourceExtentFor(refreshed, firstLayerId).Covers(30, 40).Should().BeFalse();
            CatalogResourceExtentFor(refreshed, secondLayer.StorageLayerId).Covers(30, 40).Should().BeTrue();
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{secondTable};");
        }
    }

    private async Task<PublishedLayerSummary> PublishSecondTenantLayerAsync(string secondService, string secondTable)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{secondTable} (
                id SERIAL PRIMARY KEY,
                name TEXT NOT NULL,
                population INTEGER,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO public.{secondTable} (name, population, geom)
            VALUES ('TenantBSeed', 100, ST_SetSRID(ST_Point(1, 1), 4326));
            """);
        return await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = secondTable,
            LayerName = $"Collected {secondService}",
            ServiceName = secondService,
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            CreateEditableCopy = true
        });
    }

    private async Task AddFeatureToServiceAsync(string serviceName, int? layerIndex, string addsPayload)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["adds"] = addsPayload
        });
        using var addResponse = await _client.PostAsync(
            $"/rest/services/{serviceName}/FeatureServer/{layerIndex}/applyEdits", form);
        addResponse.StatusCode.Should().Be(HttpStatusCode.OK, await addResponse.Content.ReadAsStringAsync());
    }

    private async Task AssignTenantsAsync(string firstService, string secondService)
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        await SaveMetadataGraphAsync(graph with
        {
            Revision = graph.Revision + 1,
            Services = graph.Services.Select(candidate => candidate.Metadata.Name switch
            {
                var name when name == firstService => candidate with { Metadata = candidate.Metadata with { Tenant = "tenant-a" } },
                var name when name == secondService => candidate with { Metadata = candidate.Metadata with { Tenant = "tenant-b" } },
                _ => candidate
            }).ToArray()
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_IdlePassAfterRefresh_KeepsCursorMonotonicAndEmitsNoWork()
    {
        await PublishEditableCopyAsync();
        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        await RunEditedExtentPassAsync();
        var cursorAfterFirst = await ReadExtentRefreshCursorAsync();

        var recorder = new RecordingCdnInvalidator();
        var invalidator = CreateRecordingCacheInvalidator(recorder);
        await RunEditedExtentPassWithCdnAsync(invalidator);
        var cursorAfterIdle = await ReadExtentRefreshCursorAsync();

        cursorAfterFirst.Should().BePositive();
        cursorAfterIdle.Should().BeGreaterThanOrEqualTo(cursorAfterFirst);
        recorder.Submissions.Should().BeEmpty("an idle pass with no new edits must not purge caches");
    }

    private async Task<long> ReadExtentRefreshCursorAsync()
    {
        var configuration = _fixture.Services.GetRequiredService<IConfiguration>();
        var environment = configuration["Metadata:Environment"] ?? configuration["Environment"] ?? "default";
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT generation FROM honua.layer_extent_refresh_cursor WHERE environment = @env";
        command.Parameters.AddWithValue("env", environment);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task UpdateFeatureAsync(string feature)
    {
        var result = await ApplyEditsAsync("updates", $"[{feature}]");
        var updated = result.GetProperty("updateResults")[0];
        updated.GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
    }

    private static ServedExtent CatalogResourceExtentFor(
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2Graph graph, int layerId)
    {
        var binding = graph.StorageBindings.Single(candidate => candidate.StorageLayerId == layerId);
        var bbox = graph.Resources.Single(resource => resource.Metadata.Id == binding.ResourceId).Spatial!.Bbox!;
        return new ServedExtent($"Catalog resource {layerId}", [bbox.West, bbox.South, bbox.East, bbox.North]);
    }

    private OutputCacheInvalidationService CreateRecordingCacheInvalidator(RecordingCdnInvalidator recorder)
    {
        var cdn = new CdnInvalidationService(recorder, NullLogger<CdnInvalidationService>.Instance);
        return new OutputCacheInvalidationService(
            _fixture.Services.GetService<IOutputCacheStore>(),
            _fixture.Services.GetService<IResponseCache>(),
            _fixture.Services.GetService<ICacheService>(),
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.Services.GetService<ICacheRefreshCoordinator>(),
            NullLogger<OutputCacheInvalidationService>.Instance,
            cdn);
    }

    private async Task RunEditedExtentPassWithCdnAsync(OutputCacheInvalidationService invalidator)
    {
        _ = new SchemaContext { CurrentSchema = _fixture.CurrentSchema };
        var scopeFactory = new OverridingScopeFactory(
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            invalidator);
        using var pass = new EditedLayerExtentRefreshService(
            scopeFactory,
            _fixture.Services.GetRequiredService<ILogger<EditedLayerExtentRefreshService>>());
        await pass.RefreshOnceAsync(CancellationToken.None);
    }

    private sealed class RecordingCdnInvalidator : ICdnInvalidator
    {
        private readonly ConcurrentQueue<string[]> _submissions = new();

        public IReadOnlyList<string[]> Submissions => [.. _submissions];

        public Task<CdnInvalidationResult> InvalidateAsync(
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default)
        {
            _submissions.Enqueue([.. paths]);
            return Task.FromResult(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "inv-test"));
        }
    }

    private sealed class OverridingScopeFactory(
        IServiceScopeFactory inner,
        OutputCacheInvalidationService invalidator) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new OverridingScope(inner.CreateScope(), invalidator);

        private sealed class OverridingScope(
            IServiceScope inner,
            OutputCacheInvalidationService invalidator) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider { get; } = new OverridingProvider(inner.ServiceProvider, invalidator);

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync()
            {
                if (inner is IAsyncDisposable asyncDisposable)
                {
                    return asyncDisposable.DisposeAsync();
                }

                inner.Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private sealed class OverridingProvider(
            IServiceProvider inner,
            OutputCacheInvalidationService invalidator) : IServiceProvider
        {
            public object? GetService(Type serviceType)
                => serviceType == typeof(OutputCacheInvalidationService) ? invalidator : inner.GetService(serviceType);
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
