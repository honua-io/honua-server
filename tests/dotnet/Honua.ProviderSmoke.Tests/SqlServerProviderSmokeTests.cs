// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "SqlServer")]
public sealed class SqlServerProviderSmokeTests : IClassFixture<SqlServerProviderWebAppFixture>
{
    private const string Cql2FilterUnsupportedReason =
        "Blocked on #11583: no SQL Server ISqlFilterTranslator is registered, so the " +
        "shared CQL2 pipeline emits a Postgres-flavored SqlFilter that " +
        "SqlServerFeatureQueryBuilder rejects with NotSupportedException, and " +
        "OgcFeaturesQueryHandler maps that to 500 via StandardErrorHelpers.CreateQueryFailure " +
        "instead of 400 or 501. Remove this skip once #11583 lands.";

    private readonly SqlServerProviderWebAppFixture _fixture;

    public SqlServerProviderSmokeTests(SqlServerProviderWebAppFixture fixture)
    {
        _fixture = fixture;
    }

    private HttpClient Client => _fixture.Client;

    [IntegrationTest]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task FeatureServer_QueryWithWhereClause_ReturnsFilteredFeatures()
    {
        var response = await Client.GetAsync(
            $"/rest/services/{ProviderSmokeGraph.ServiceName}/FeatureServer/{ProviderSmokeGraph.LayerId}/query" +
            $"?where={Uri.EscapeDataString("type='commercial'")}&outFields=*&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.CommercialCount);
        foreach (var feature in features)
        {
            feature.GetProperty("attributes").GetProperty("type").GetString().Should().Be("commercial");
        }
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task FeatureServer_QueryWithBbox_ReturnsWindowedFeatures()
    {
        // Filter geometries are translated to the plain WKB flavor SQL Server's
        // geometry::STGeomFromWKB(wkb, srid) expects; an embedded SRID header corrupts
        // ring/point-count parsing and makes every bbox query 500.
        var (west, south, east, north) = ProviderSmokeData.NarrowBbox;
        var response = await Client.GetAsync(
            $"/rest/services/{ProviderSmokeGraph.ServiceName}/FeatureServer/{ProviderSmokeGraph.LayerId}/query" +
            $"?where=1%3D1&geometry={west},{south},{east},{north}&geometryType=esriGeometryEnvelope" +
            "&inSR=4326&spatialRel=esriSpatialRelIntersects&outFields=*&f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();

        features.Should().HaveCount(ProviderSmokeData.NarrowBboxCount);
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task OgcFeatures_Items_ReturnsAllSeededFeatures()
    {
        var response = await Client.GetAsync($"/ogc/features/collections/{ProviderSmokeGraph.LayerId}/items");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(ProviderSmokeData.Parcels.Count);
    }

    [IntegrationTest(Skip = Cql2FilterUnsupportedReason)]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.CqlFilter)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task OgcFeatures_ItemsWithCql2Filter_NotSupportedForSqlServer()
    {
        var filter = Uri.EscapeDataString("type = 'commercial'");
        var response = await Client.GetAsync(
            $"/ogc/features/collections/{ProviderSmokeGraph.LayerId}/items?filter={filter}");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotImplemented);
        body.Should().NotContainAny("Exception", "SqlClient", "stack");
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task OData_Features_ReturnsAllSeededFeatures()
    {
        var response = await Client.GetAsync($"/odata/Features({ProviderSmokeGraph.LayerId})");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("value").GetArrayLength().Should().Be(ProviderSmokeData.Parcels.Count);
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.OgcApiTiles)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public async Task Tiles_RasterTile_ReturnsNonEmptyPng()
    {
        // WorldCRS84Quad (native EPSG:4326, matching the seeded layer's storage SRID), not
        // WebMercatorQuad (EPSG:3857): a WebMercatorQuad tile request would require the
        // provider to reproject 4326 storage geometry into 3857 tile space. WorldCRS84Quad
        // needs no reprojection. Zoom 0 / row 0 / col 0 covers the western hemisphere
        // (-180..0 longitude), so the seeded parcels (~-122 longitude) always fall inside it.
        // PNG (not the MVT default): raster tiles route to SQL Server through
        // FeatureProviderQueryRouter; vector/MVT tiles remain a separate,
        // pre-existing capability gap (no provider besides PostGIS implements ITileProvider).
        var response = await Client.GetAsync(
            $"/ogc/tiles/collections/{ProviderSmokeGraph.LayerId}/tiles/WorldCRS84Quad/0/0/0?f=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task OData_CreateUpdateDelete_SecondaryReadOnlyProvider_Returns501AndLeavesDataUnchanged()
    {
        // SQL Server is a read/query-only additional provider (Writer is null,
        // FeatureProviderEditCapabilities.ReadOnly). The OData adapter's write-support
        // guard (ODataFeatureProviderResolver.CheckWriteSupportAsync) must fail closed
        // for layers routed to a secondary provider: a clean 501 ProviderWriteNotSupported
        // for create, update, and delete — never a 500, and never a write applied to the
        // primary (Postgres) provider for a SQL-Server-backed layer.
        using var createContent = new StringContent(
            /*lang=json,strict*/ """{"Attributes":{"name":"Should Not Exist","type":"commercial"}}""",
            Encoding.UTF8,
            "application/json");
        var createResponse = await Client.PostAsync(
            $"/odata/Layers({ProviderSmokeGraph.LayerId})/Features",
            createContent);
        await AssertProviderWriteNotSupportedAsync(createResponse);

        using var updateContent = new StringContent(
            /*lang=json,strict*/ """{"Attributes":{"name":"Should Not Change"}}""",
            Encoding.UTF8,
            "application/json");
        using var updateRequest = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/odata/Layers({ProviderSmokeGraph.LayerId})/Features(1)")
        {
            Content = updateContent,
        };
        var updateResponse = await Client.SendAsync(updateRequest);
        await AssertProviderWriteNotSupportedAsync(updateResponse);

        var deleteResponse = await Client.DeleteAsync(
            $"/odata/Layers({ProviderSmokeGraph.LayerId})/Features(2)");
        await AssertProviderWriteNotSupportedAsync(deleteResponse);

        // Round-trip proof: the rejected mutations changed nothing in the SQL
        // Server-backed layer — all 5 seeded rows are still served.
        var readResponse = await Client.GetAsync($"/odata/Features({ProviderSmokeGraph.LayerId})");
        readResponse.StatusCode.Should().Be(HttpStatusCode.OK, await readResponse.Content.ReadAsStringAsync());

        using var document = JsonDocument.Parse(await readResponse.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("value").GetArrayLength().Should().Be(ProviderSmokeData.Parcels.Count);
    }

    private static async Task AssertProviderWriteNotSupportedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented, body);
        body.Should().Contain("ProviderWriteNotSupported");
        // Sanitized rejection — no provider internals, SQL, or stack traces.
        body.Should().NotContainAny("Exception", "SqlClient", "stack");
    }
}
