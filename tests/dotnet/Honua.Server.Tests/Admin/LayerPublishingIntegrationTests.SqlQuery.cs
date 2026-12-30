// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Wfs20, TestProtocols.OgcApiFeatures, TestProtocols.Wms13)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task PublishSqlQueryLayer_ViaAdminHttp_FiltersAcrossOgcWfsAndWmsAndRejectsInvalidParams()
    {
        var table = $"sqlq_cities_{Guid.NewGuid():N}";
        var layerName = $"SqlCities_{table}";
        try
        {
            await SeedSqlQueryCitiesTableAsync(table);
            var layer = await PublishLayerAsync(BuildSqlQueryPublishRequest(table, layerName));
            TrackPublishedLayer(layer);

            var binding = _fixture.GetCurrentV2GraphSnapshot().Graph.StorageBindings
                .Single(candidate => candidate.StorageLayerId == layer.StorageLayerId);
            binding.StorageType.Should().Be(MetadataV2StorageType.SqlQuery);
            binding.SqlQuery.Should().NotBeNull();

            await AssertOgcFeaturesSqlQueryBehaviorAsync(layer.StorageLayerId);
            await AssertWfsSqlQueryBehaviorAsync(layerName);
            await AssertWmsSqlQueryBehaviorAsync(layerName);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSqlQueryLayer_WithoutIntegerKey_IsRejectedWithBadRequest()
    {
        var table = $"sqlq_nokey_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (code text PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326) NOT NULL);
                INSERT INTO public.{table} VALUES ('a', 'Honolulu', ST_SetSRID(ST_MakePoint(-157.8583, 21.3069), 4326));
                """);

            var (status, payload) = await PostPublishLayerAsync(new PublishLayerRequest
            {
                LayerName = $"NoKey_{table}",
                ServiceName = _serviceName,
                PrimaryKey = "code",
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                SqlQuery = new MetadataV2SqlQueryBinding
                {
                    Sql = $"SELECT code, name, geom FROM public.{table}"
                }
            });

            status.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain("integer");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_WithoutSqlQueryAndMissingSchemaOrTable_IsRejectedWithBadRequest()
    {
        var (missingSchemaStatus, missingSchemaPayload) = await PostPublishLayerAsync(new PublishLayerRequest
        {
            Table = _tableName,
            LayerName = $"MissingSchema_{_tableName}",
            ServiceName = _serviceName,
        });
        missingSchemaStatus.Should().Be(HttpStatusCode.BadRequest, missingSchemaPayload);
        missingSchemaPayload.Should().Contain("Schema");

        var (missingTableStatus, missingTablePayload) = await PostPublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            LayerName = $"MissingTable_{_tableName}",
            ServiceName = _serviceName,
        });
        missingTableStatus.Should().Be(HttpStatusCode.BadRequest, missingTablePayload);
        missingTablePayload.Should().Contain("Table");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishSqlQueryLayer_IntoExistingWebMercatorService_ReprojectsOutputAndBoundingBoxFilter()
    {
        var baseTable = $"sqlq_base3857_{Guid.NewGuid():N}";
        var queryTable = $"sqlq_src4326_{Guid.NewGuid():N}";
        try
        {
            await SeedBaseWebMercatorAndSqlQueryTablesAsync(baseTable, queryTable);
            var sqlLayer = await PublishSqlQueryIntoWebMercatorServiceAsync(baseTable, queryTable);
            AssertSqlQueryLayerSrids(sqlLayer, expectedStorageSrid: 4326, expectedPublishedSrid: 3857);
            await AssertWebMercatorSqlQueryOutputAndBboxAsync(sqlLayer.ServiceLayerIndex!.Value);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP TABLE IF EXISTS public.{queryTable}; DROP TABLE IF EXISTS public.{baseTable};");
        }
    }

    [IntegrationTheory]
    [InlineData("", null, "Unable to determine the SRID")]
    [InlineData("(1, ST_MakePoint(1, 2))", 4326, "without an SRID")]
    [InlineData("(1, NULL), (2, ST_SetSRID(ST_MakePoint(1, 2), 4326)), (3, ST_MakePoint(1, 2))", 4326, "without an SRID")]
    [InlineData("(1, ST_SetSRID(ST_MakePoint(1, 2), 4326)), (2, ST_SetSRID(ST_MakePoint(1, 2), 3857))", 4326, "more than one SRID")]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishSqlQueryLayer_GeometriesWithoutOneKnownSrid_IsRefused(string rows, int? requestedSrid, string reason)
    {
        var table = $"sqlq_srids_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"CREATE TABLE public.{table} (id integer PRIMARY KEY, geom geometry);"
            + (rows.Length == 0 ? string.Empty : $"INSERT INTO public.{table} VALUES {rows};"));
        try
        {
            var (status, payload) = await PostPublishLayerAsync(SqlQueryGeometryRequest(table, requestedSrid));

            status.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain(reason);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private PublishLayerRequest SqlQueryGeometryRequest(string table, int? srid) => new()
    {
        LayerName = $"SqlSrids_{table}",
        ServiceName = _serviceName,
        PrimaryKey = "id",
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = srid,
        StorageMode = "source",
        Enabled = true,
        SqlQuery = new MetadataV2SqlQueryBinding { Sql = $"SELECT id, geom FROM public.{table}" }
    };

    private async Task SeedBaseWebMercatorAndSqlQueryTablesAsync(string baseTable, string queryTable)
    {
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{baseTable} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Point, 3857) NOT NULL);
            INSERT INTO public.{baseTable} VALUES (1, 'Anchor', ST_Transform(ST_SetSRID(ST_MakePoint(-157.8583, 21.3069), 4326), 3857));
            """);
        await SeedSqlQueryCitiesTableAsync(queryTable);
    }

    private async Task<PublishedLayerSummary> PublishSqlQueryIntoWebMercatorServiceAsync(string baseTable, string queryTable)
    {
        var baseLayer = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = baseTable,
            LayerName = $"Base3857_{baseTable}",
            ServiceName = _serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 3857,
            StorageMode = "source",
            Enabled = true
        });
        TrackPublishedLayer(baseLayer);

        var sqlLayer = await PublishLayerAsync(new PublishLayerRequest
        {
            LayerName = $"SqlCities4326_{queryTable}",
            ServiceName = _serviceName,
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            StorageMode = "source",
            Enabled = true,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = $"SELECT id, name, geom FROM public.{queryTable}" }
        });
        TrackPublishedLayer(sqlLayer);
        return sqlLayer;
    }

    private void AssertSqlQueryLayerSrids(PublishedLayerSummary sqlLayer, int expectedStorageSrid, int expectedPublishedSrid)
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var binding = snapshot.StorageBindings.Single(candidate => candidate.StorageLayerId == sqlLayer.StorageLayerId);
        var resource = snapshot.Resources.Single(candidate => candidate.Metadata.Id == binding.ResourceId);
        resource.Spatial!.StorageCrs!.Srid.Should().Be(expectedStorageSrid);
        resource.Spatial.SpatialReference!.Srid.Should().Be(expectedPublishedSrid);
    }

    private async Task AssertWebMercatorSqlQueryOutputAndBboxAsync(int layerIndex)
    {
        using var defaultResponse = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{layerIndex}/query?where=id%3D1&outFields=name&f=json");
        var defaultPayload = await defaultResponse.Content.ReadAsStringAsync();
        defaultResponse.StatusCode.Should().Be(HttpStatusCode.OK, defaultPayload);
        using (var doc = JsonDocument.Parse(defaultPayload))
        {
            doc.RootElement.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
            var geometry = doc.RootElement.GetProperty("features").EnumerateArray()
                .Should().ContainSingle().Subject.GetProperty("geometry");
            geometry.GetProperty("x").GetDouble().Should().BeApproximately(-17572704.0, 500.0);
            geometry.GetProperty("y").GetDouble().Should().BeApproximately(2428561.0, 500.0);
        }

        using var bboxResponse = await _client.GetAsync(
            $"/rest/services/{_serviceName}/FeatureServer/{layerIndex}/query?where=1%3D1&outFields=name&geometry=-17580000,2420000,-17565000,2435000&geometryType=esriGeometryEnvelope&inSR=3857&spatialRel=esriSpatialRelIntersects&f=json");
        var bboxPayload = await bboxResponse.Content.ReadAsStringAsync();
        bboxResponse.StatusCode.Should().Be(HttpStatusCode.OK, bboxPayload);
        using var bboxDoc = JsonDocument.Parse(bboxPayload);
        var names = bboxDoc.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("attributes").GetProperty("name").GetString()!)
            .ToArray();
        names.Should().Equal(["Honolulu"]);
    }

    private Task SeedSqlQueryCitiesTableAsync(string table) => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
        CREATE TABLE public.{table} (
            id integer PRIMARY KEY,
            name text NOT NULL,
            region text NOT NULL,
            population integer NOT NULL,
            geom geometry(Point, 4326) NOT NULL
        );
        INSERT INTO public.{table} VALUES
            (1, 'Honolulu', 'oahu', 350000, ST_SetSRID(ST_MakePoint(-157.8583, 21.3069), 4326)),
            (2, 'Kailua', 'oahu', 40000, ST_SetSRID(ST_MakePoint(-157.7394, 21.4022), 4326)),
            (3, 'Kahului', 'maui', 28000, ST_SetSRID(ST_MakePoint(-156.4700, 20.8893), 4326));
        """);

    private PublishLayerRequest BuildSqlQueryPublishRequest(string table, string layerName) => new()
    {
        LayerName = layerName,
        ServiceName = _serviceName,
        PrimaryKey = "id",
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        StorageMode = "source",
        Enabled = true,
        SqlQuery = new MetadataV2SqlQueryBinding
        {
            Sql = $"SELECT id, name, region, population, geom FROM public.{table} WHERE population >= %min_pop% AND (:region = 'all' OR region = :region)",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "35000", ValidationPattern = "[0-9]+", DataType = SqlQueryParameterType.Int },
                new SqlQueryParameterDefinition { Name = "region", DefaultValue = "all", ValidationPattern = "[a-z]+", DataType = SqlQueryParameterType.Text }
            ]
        }
    };

    private async Task AssertOgcFeaturesSqlQueryBehaviorAsync(int layerId)
    {
        var defaultNames = await ReadFeatureNamesAsync($"/ogc/features/collections/{layerId}/items?f=json");
        defaultNames.Should().BeEquivalentTo(["Honolulu", "Kailua"]);

        var filteredNames = await ReadFeatureNamesAsync(
            $"/ogc/features/collections/{layerId}/items?f=json&min_pop=100000&sqlParam.region=oahu");
        filteredNames.Should().Equal(["Honolulu"]);

        var viewParamsNames = await ReadFeatureNamesAsync(
            $"/ogc/features/collections/{layerId}/items?f=json&viewparams=min_pop:100000;region:oahu");
        viewParamsNames.Should().Equal(["Honolulu"]);

        using var invalid = await _client.GetAsync(
            $"/ogc/features/collections/{layerId}/items?f=json&min_pop=invalid_alpha");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task AssertWfsSqlQueryBehaviorAsync(string layerName)
    {
        var baseUrl = $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={_serviceName}:{layerName}&OUTPUTFORMAT=application/json";
        var defaultNames = await ReadFeatureNamesAsync(baseUrl);
        defaultNames.Should().BeEquivalentTo(["Honolulu", "Kailua"]);

        var filteredNames = await ReadFeatureNamesAsync($"{baseUrl}&VIEWPARAMS=min_pop:100000;region:oahu");
        filteredNames.Should().Equal(["Honolulu"]);

        using var invalid = await _client.GetAsync($"{baseUrl}&VIEWPARAMS=min_pop:notdigits");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task AssertWmsSqlQueryBehaviorAsync(string layerName)
    {
        var baseUrl = $"/ogc/services/{_serviceName}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&LAYERS={_serviceName}:{layerName}&STYLES=&CRS=EPSG:4326&BBOX=19,-159,22,-155&WIDTH=64&HEIGHT=64&FORMAT=image/png";
        using var valid = await _client.GetAsync($"{baseUrl}&VIEWPARAMS=min_pop:100000;region:oahu");
        valid.StatusCode.Should().Be(HttpStatusCode.OK, await valid.Content.ReadAsStringAsync());

        using var invalid = await _client.GetAsync($"{baseUrl}&VIEWPARAMS=min_pop:badvalue");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<string[]> ReadFeatureNamesAsync(string url)
    {
        using var response = await _client.GetAsync(url);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return [.. document.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties").GetProperty("name").GetString()!)];
    }
}
