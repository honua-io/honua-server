// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "Databricks")]
public sealed class DatabricksProviderSmokeTests(DatabricksProviderWebAppFixture fixture)
    : IClassFixture<DatabricksProviderWebAppFixture>
{
    private const string PreTranslatedSqlFilterUnsupportedReason =
        "Documented secondary-provider limitation matching SqlServerProviderSmokeTests: " +
        "no Databricks ISqlFilterTranslator is registered in the shared pipeline, so OGC API " +
        "CQL2 and OData $filter emit a primary-provider SqlFilter with Where=null that " +
        "DatabricksFeatureQueryBuilder explicitly rejects with NotSupportedException. " +
        "FeatureServer's canonical where= path works and is covered by " +
        "FeatureServer_QueryWithWhereClause_ReturnsFilteredFeatures.";

    private HttpClient Client => fixture.Client;

    [IntegrationTest]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task FeatureServer_QueryWithWhereClause_ReturnsFilteredFeatures()
    {
        await ProviderSmokeProtocolChecks.AssertFeatureServerWhereAsync(Client);
        fixture.StubHandler.RequestCount.Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public Task FeatureServer_QueryWithBbox_ReturnsWindowedFeatures()
        => ProviderSmokeProtocolChecks.AssertFeatureServerBboxAsync(Client);

    [IntegrationTest]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public Task OgcFeatures_Items_ReturnsAllSeededFeatures()
        => ProviderSmokeProtocolChecks.AssertOgcFeaturesItemsAsync(Client);

    [IntegrationTest(Skip = PreTranslatedSqlFilterUnsupportedReason)]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.CqlFilter)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public Task OgcFeatures_ItemsWithCql2Filter_NotSupportedForDatabricks() => Task.CompletedTask;

    [IntegrationTest]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})")]
    public Task OData_Features_ReturnsAllSeededFeatures()
        => ProviderSmokeProtocolChecks.AssertODataFeaturesAsync(Client);

    [IntegrationTest(Skip = PreTranslatedSqlFilterUnsupportedReason)]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.ODataFilter)]
    [Endpoint("GET /odata/Features({layerId})?$filter=name eq 'value'")]
    public Task OData_FeaturesWithFilter_NotSupportedForDatabricks() => Task.CompletedTask;

    [IntegrationTest]
    [Protocol(ProtocolNames.OgcApiTiles)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public Task Tiles_TileJson_ReturnsMetadata()
        => ProviderSmokeProtocolChecks.AssertTileJsonAsync(Client);

    [IntegrationTest]
    [Protocol(ProtocolNames.OgcApiTiles)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public Task Tiles_RasterTile_ReturnsNonEmptyPng()
        => ProviderSmokeProtocolChecks.AssertRasterTileAsync(Client);
}
