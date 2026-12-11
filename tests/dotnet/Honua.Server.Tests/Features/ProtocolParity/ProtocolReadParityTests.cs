// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ProtocolParity;

// One logical query, every read protocol: each answer is reduced to canonical ids, attribute values and
// EPSG:4326 vertices (with Z) and compared with the seed, so a defect repeated across protocols shows up
// as one row per protocol instead of one live report at a time.
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.Stac,
    TestProtocols.FeatureServer, TestProtocols.Admin, TestProtocols.Grpc, TestProtocols.Mcp)]
public sealed class ProtocolReadParityTests(ProtocolParityFixture fixture) : IClassFixture<ProtocolParityFixture>
{
    public static readonly IReadOnlyList<IParitySurface> Surfaces =
    [
        new OgcFeaturesSurface("json"),
        new OgcFeaturesSurface("csv"),
        new WfsSurface("application/json"),
        new WfsSurface("text/csv"),
        new ODataSurface(),
        new StacSurface(),
        new GeoServicesQuerySurface("json"),
        new GeoServicesQuerySurface("geojson"),
        new LayerExportCsvSurface(),
        new GrpcQuerySurface(),
        new McpQuerySurface(),
    ];

    public static IEnumerable<ParityCase> Matrix =>
        from surface in Surfaces
        from layer in ParityLayers.All
        from query in ParityQueries.All
        where surface.Serves(query)
        select new ParityCase(surface.Name, layer.Key, query);

    public static TheoryData<string, string, ParityQuery> ActiveCases => Rows(issue: null);

    public static TheoryData<string, string, ParityQuery> ProjectedWorldBboxCases => Rows(ParityKnownMismatches.ProjectedWorldBboxMatchesNothing);

    public static TheoryData<string, string, ParityQuery> WfsProjectedCrsCases => Rows(ParityKnownMismatches.WfsGeoJsonOmitsProjectedCrs);

    public static TheoryData<string, string, ParityQuery> StacMalformedLimitCases => Rows(ParityKnownMismatches.StacMalformedLimitHasEmptyBody);

    public static TheoryData<string, string, ParityQuery> HttpZCases => Rows(ParityKnownMismatches.HttpReadersDropZ);

    public static TheoryData<string, string, ParityQuery> McpZCases => Rows(ParityKnownMismatches.McpDropsZ);

    public static TheoryData<string, string, ParityQuery> StacNullPropertyCases => Rows(ParityKnownMismatches.StacOmitsNullProperties);

    [IntegrationTheory]
    [MemberData(nameof(ActiveCases))]
    [MemberData(nameof(ProjectedWorldBboxCases), Skip = "honua-io/honua-server#10942: a world bbox on a projected-CRS layer matches nothing")]
    [MemberData(nameof(WfsProjectedCrsCases), Skip = "honua-io/honua-server#10946: WFS GeoJSON in a projected default CRS has no crs member")]
    [MemberData(nameof(StacMalformedLimitCases), Skip = "honua-io/honua-server#10972: STAC answers a malformed limit with an empty 400")]
    [MemberData(nameof(HttpZCases), Skip = "honua-io/honua-server#10945: OGC API Features, WFS, OData, STAC and CSV drop Z")]
    [MemberData(nameof(McpZCases), Skip = "honua-io/honua-server#10990: MCP honua_query_features drops Z")]
    [MemberData(nameof(StacNullPropertyCases), Skip = "honua-io/honua-server#10991: STAC items omit null-valued properties")]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [Endpoint("GET /odata/Layers({layerId})/Features({objectId})")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /stac/collections/{collectionId}/items/{itemId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task Read_SameLogicalQueryOnEveryProtocol_MatchesTheSeededRows(string surface, string layer, ParityQuery query)
    {
        var published = fixture[layer];

        var outcome = await Surfaces.Single(candidate => candidate.Name == surface).ReadAsync(fixture, published, query);

        string.Join(Environment.NewLine, ParityComparer.Differences(published.Layer, query, outcome)).Should().BeEmpty(
            "{0} {1} on layer {2} must match the seed.{3}Request: {4}{3}Response: {5}",
            surface, query, layer, Environment.NewLine, outcome.Request, outcome.Excerpt);
    }

    [UnitTest]
    public void Matrix_EveryKnownMismatchCoversACaseAndRunsAsASkippedRowNamingItsIssue()
    {
        var matrix = Matrix.ToArray();
        var skipReasons = typeof(ProtocolReadParityTests)
            .GetMethod(nameof(Read_SameLogicalQueryOnEveryProtocol_MatchesTheSeededRows))!
            .GetCustomAttributes(typeof(MemberDataAttribute), inherit: false)
            .Cast<MemberDataAttribute>()
            .Select(static data => data.Skip)
            .OfType<string>()
            .ToArray();

        matrix.Should().OnlyHaveUniqueItems();
        matrix.Length.Should().Be(Surfaces.Sum(surface => ParityQueries.All.Count(surface.Serves)) * ParityLayers.All.Count);
        ParityKnownMismatches.All.Should().OnlyContain(mismatch => matrix.Any(mismatch.Covers));
        ParityKnownMismatches.All.Should().OnlyContain(mismatch =>
            skipReasons.Count(reason => reason.Contains($"#{mismatch.Issue}:", StringComparison.Ordinal)) == 1);
    }

    private static TheoryData<string, string, ParityQuery> Rows(int? issue)
    {
        var rows = new TheoryData<string, string, ParityQuery>();
        foreach (var parityCase in Matrix.Where(parityCase => ParityKnownMismatches.IssueFor(parityCase) == issue))
        {
            rows.Add(parityCase.Surface, parityCase.Layer, parityCase.Query);
        }

        return rows;
    }
}
