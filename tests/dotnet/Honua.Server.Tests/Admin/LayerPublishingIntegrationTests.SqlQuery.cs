// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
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
