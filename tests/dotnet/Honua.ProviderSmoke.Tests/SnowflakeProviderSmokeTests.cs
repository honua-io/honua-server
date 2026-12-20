// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "Snowflake")]
[Trait("Evidence", "RealWarehouse")]
public sealed class SnowflakeProviderSmokeTests
{
    internal const string ConnectionEnvVar = "HONUA_SNOWFLAKE_TEST_CONNECTION";
    private const string SkipReason = "missing-credential:" + ConnectionEnvVar;

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public Task FeatureServer_QueryWithWhereClause_ReturnsFilteredFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public Task FeatureServer_QueryWithBbox_ReturnsWindowedFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public Task OgcFeatures_Items_ReturnsAllSeededFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.OgcApiFeatures)]
    [Operation(Operations.CqlFilter)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public Task OgcFeatures_ItemsWithCql2Filter_ReturnsFilteredFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})")]
    public Task OData_Features_ReturnsAllSeededFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.ODataV4)]
    [Operation(Operations.ODataFilter)]
    [Endpoint("GET /odata/Features({layerId})?$filter=name eq 'value'")]
    public Task OData_FeaturesWithFilter_ReturnsFilteredFeatures()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.OgcApiTiles)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public Task Tiles_TileJson_ReturnsMetadata()
        => throw LiveFixtureRequired();

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Protocol(ProtocolNames.OgcApiTiles)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public Task Tiles_RasterTile_ReturnsNonEmptyPng()
        => throw LiveFixtureRequired();

    private static NotSupportedException LiveFixtureRequired()
        => new("Live Snowflake HTTP-stack smoke fixture is not configured in this test host; provide a seeded Snowflake fixture before running with " + ConnectionEnvVar + ".");
}
