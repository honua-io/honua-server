// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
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
}
