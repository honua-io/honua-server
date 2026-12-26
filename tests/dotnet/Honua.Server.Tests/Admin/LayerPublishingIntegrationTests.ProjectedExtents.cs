// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers/extents/refresh")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task PublishAndRefreshProjectedLayer_MetadataBoundsUsePublishedCrs()
    {
        var table = $"projected_extent_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Point, 3857) NOT NULL);
                INSERT INTO public.{table} VALUES
                    (1, 'first', ST_SetSRID(ST_Point(100, 200), 3857)),
                    (2, 'second', ST_SetSRID(ST_Point(300, 400), 3857));
                """);

            var layer = await PublishLayerAsync(new PublishLayerRequest
            {
                Schema = "public",
                Table = table,
                LayerName = "Projected extent",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 3857,
                PrimaryKey = "id",
                Fields = _idNameFields,
                Enabled = true
            });
            TrackPublishedLayer(layer);

            await AssertProjectedMetadataBoundsAsync(100, 200, 300, 400);
            // Catalog caches retain their existing WGS84 contract.
            await AssertPersistedExtentAsync(0.0008983153, 0.0017966306, 0.0026949459, 0.0035932611, 0.0000001);

            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                INSERT INTO public.{table} VALUES
                    (3, 'third', ST_SetSRID(ST_Point(500, 600), 3857));
                """);
            using var refreshed = await _client.PostAsync(
                $"/api/v1/admin/connections/{_connectionId}/layers/extents/refresh?serviceName={_serviceName}",
                content: null);
            refreshed.StatusCode.Should().Be(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());

            await AssertProjectedMetadataBoundsAsync(100, 200, 500, 600);
            await AssertPersistedExtentAsync(0.0008983153, 0.0017966306, 0.0044915764, 0.0053898917, 0.0000001);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishProjectedPoints_AdvertisedCrs84Extent_ContainsEveryFeature()
    {
        var table = $"projected_edge_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Point, 3857) NOT NULL);
                INSERT INTO public.{table} VALUES
                    (1, 'NYC', ST_SetSRID(ST_Point(-8238310.24, 4970071.58), 3857)),
                    (2, 'London', ST_SetSRID(ST_Point(-14226.63, 6711542.47), 3857));
                """);

            _layerId = (await PublishLayerAsync(ProjectedEdgeRequest(table))).StorageLayerId;

            var (west, south, east, north) = await ReadAdvertisedCrs84ExtentAsync();

            using var items = JsonDocument.Parse(await ReadOgcItemsAsync("limit=10"));
            var features = items.RootElement.GetProperty("features");
            features.GetArrayLength().Should().Be(2);
            foreach (var feature in features.EnumerateArray())
            {
                var coordinates = feature.GetProperty("geometry").GetProperty("coordinates");
                coordinates[0].GetDouble().Should().BeInRange(west, east);
                coordinates[1].GetDouble().Should().BeInRange(south, north);
            }

            var bbox = string.Create(CultureInfo.InvariantCulture, $"{west},{south},{east},{north}");
            using var filtered = JsonDocument.Parse(await ReadOgcItemsAsync($"limit=10&bbox={bbox}"));
            filtered.RootElement.GetProperty("features").GetArrayLength().Should().Be(2);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task PublishAndCopyProjected26904Layer_LayerAndServiceDocumentsReportProjectedExtent()
    {
        var table = $"projected_26904_{Guid.NewGuid():N}";
        try
        {
            await SeedHonolulu26904TableAsync(table);
            var published = await PublishLayerAsync(Honolulu26904LayerRequest(table));
            TrackPublishedLayer(published);

            await AssertHonolulu26904ExtentsAsync(published.ServiceLayerIndex);
            var copiedIndex = await CopyLayerInFixtureSchemaAsync(published.StorageLayerId, "UTM Honolulu copy");
            await AssertHonolulu26904ExtentsAsync(copiedIndex);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private Task SeedHonolulu26904TableAsync(string table)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(Point, 26904) NOT NULL);
            INSERT INTO public.{table} VALUES
                (1, 'west', ST_Transform(ST_SetSRID(ST_Point(-157.9077, 21.2953), 4326), 26904)),
                (2, 'east', ST_Transform(ST_SetSRID(ST_Point(-157.8059, 21.3674), 4326), 26904));
            """);

    private PublishLayerRequest Honolulu26904LayerRequest(string table) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = "UTM Honolulu",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 26904,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true
    };

    private async Task AssertHonolulu26904ExtentsAsync(int? layerIndex)
    {
        var bounds = (613302.2939, 2355222.5932, 623802.3397, 2363280.2266);
        await AssertFeatureServerExtentAsync(new FeatureServerExtentExpectation
        {
            Url = $"/rest/services/{_serviceName}/FeatureServer/{layerIndex}?f=json",
            ExpectedWkid = 26904,
            Bounds = bounds,
            PropertyName = "extent"
        });
        await AssertFeatureServerExtentAsync(new FeatureServerExtentExpectation
        {
            Url = $"/rest/services/{_serviceName}/FeatureServer?f=json",
            ExpectedWkid = 26904,
            Bounds = bounds,
            PropertyName = "fullExtent"
        });
    }

    private readonly record struct FeatureServerExtentExpectation
    {
        public required string Url { get; init; }

        public required int ExpectedWkid { get; init; }

        public required (double MinX, double MinY, double MaxX, double MaxY) Bounds { get; init; }

        public required string PropertyName { get; init; }
    }

    private async Task<int> CopyLayerInFixtureSchemaAsync(int sourceLayerId, string targetLayerName)
    {
        var previousSchema = SchemaContext.AmbientCurrentSchema;
        var schemaContext = new SchemaContext();
        try
        {
            // PublishLayerAsync ran over HTTP with X-Honua-Test-Schema, so align the
            // ambient schema before invoking in-process services against the same graph.
            schemaContext.CurrentSchema = _fixture.CurrentSchema;
            var copied = await _fixture.GetService<IFeatureLayerCopyService>().CopyAsync(
                sourceLayerId, targetLayerName, new FeatureQuery(),
                Guid.NewGuid().ToString("N"), 1_000_000, CancellationToken.None);
            var snapshot = await _fixture.GetService<IMetadataV2GraphProvider>().GetCurrentAsync();
            var copiedResource = snapshot.Index.ResourcesByStorageLayerId[copied.LayerId];
            return snapshot.Graph.Publications
                .First(p => p.ResourceId == copiedResource.Metadata.Id && snapshot.IsRoutable(p))
                .LayerIndex ?? throw new InvalidOperationException("Copied layer publication has no layer index.");
        }
        finally
        {
            schemaContext.CurrentSchema = previousSchema;
        }
    }

    private async Task AssertFeatureServerExtentAsync(FeatureServerExtentExpectation expectation)
    {
        using var response = await _client.GetAsync(expectation.Url);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var extent = document.RootElement.GetProperty(expectation.PropertyName);
        extent.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(expectation.ExpectedWkid);
        extent.GetProperty("xmin").GetDouble().Should().BeApproximately(expectation.Bounds.MinX, 1.0);
        extent.GetProperty("ymin").GetDouble().Should().BeApproximately(expectation.Bounds.MinY, 1.0);
        extent.GetProperty("xmax").GetDouble().Should().BeApproximately(expectation.Bounds.MaxX, 1.0);
        extent.GetProperty("ymax").GetDouble().Should().BeApproximately(expectation.Bounds.MaxY, 1.0);
    }

    private PublishLayerRequest ProjectedEdgeRequest(string table) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = "Projected edge points",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 3857,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true
    };

    private async Task<(double West, double South, double East, double North)> ReadAdvertisedCrs84ExtentAsync()
    {
        using var response = await _client.GetAsync($"/ogc/features/collections/{_layerId}?f=json");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var collection = JsonDocument.Parse(payload);
        var bbox = collection.RootElement.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0];
        return (bbox[0].GetDouble(), bbox[1].GetDouble(), bbox[2].GetDouble(), bbox[3].GetDouble());
    }

    private async Task AssertProjectedMetadataBoundsAsync(double xmin, double ymin, double xmax, double ymax)
    {
        using var response = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var extent = document.RootElement.GetProperty("extent");
        extent.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
        extent.GetProperty("xmin").GetDouble().Should().BeApproximately(xmin, 0.0001);
        extent.GetProperty("ymin").GetDouble().Should().BeApproximately(ymin, 0.0001);
        extent.GetProperty("xmax").GetDouble().Should().BeApproximately(xmax, 0.0001);
        extent.GetProperty("ymax").GetDouble().Should().BeApproximately(ymax, 0.0001);
    }
}
