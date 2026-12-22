// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
[Collection("Database.OgcApiTiles")]
public sealed class OgcTilesTileMatrixSetCatalogTests : IAsyncLifetime
{
    private const string NztmId = "NZTM2000Quad";
    private const string Utm33NorthId = "UTM33NWGS84Quad";
    private const string Utm33SouthId = "UTM33SWGS84Quad";
    private const double ScaleRelativeTolerance = 1e-9;

    private readonly WebAppFixture _fixture = new WebAppFixture().OverrideConfiguration(new Dictionary<string, string?>
    {
        ["TileMatrixSets:Catalog:0"] = NztmId,
        ["TileMatrixSets:Catalog:1"] = Utm33NorthId,
        ["TileMatrixSets:Catalog:2"] = Utm33SouthId,
    });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // protects=configured catalogue ids are advertised next to the built-ins; fails_when=TileMatrixSets:Catalog is not bound or the list omits an opted-in grid; no_claim=grids that were not opted in
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets")]
    public async Task GetTileMatrixSets_CatalogOptIn_ListsBuiltInsAndOptedInGrids()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tileMatrixSets");

        response.Be200Ok();
        var list = await response.Content.ReadFromJsonAsync<TileMatrixSetsList>();
        list!.TileMatrixSets.Select(item => item.Id).Should().Equal(
            TileMatrixSetRegistry.WebMercatorQuadId,
            TileMatrixSetRegistry.WorldCrs84QuadId,
            NztmId,
            Utm33NorthId,
            Utm33SouthId);
    }

    // protects=opted-in catalogue grids are offered as tilesets on dataset and collection tiles; fails_when=a tileset list skips a catalogue grid; no_claim=tile rendering in those grids
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tiles")]
    public async Task GetDatasetTilesets_CatalogOptIn_IncludesOptedInGrids()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/tiles?collections=0");

        response.Be200Ok();
        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets!.Tilesets.Select(tileset => tileset.TileMatrixSetId).Should().Contain([NztmId, Utm33NorthId]);
    }

    // protects=opted-in catalogue grids are offered on a collection's tileset list; fails_when=the collection list skips a catalogue grid; no_claim=tile rendering in those grids
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles")]
    public async Task GetCollectionTilesets_CatalogOptIn_IncludesOptedInGrids()
    {
        var response = await _fixture.Client.GetAsync("/ogc/tiles/collections/0/tiles");

        response.Be200Ok();
        var tilesets = await response.Content.ReadFromJsonAsync<TileSetsList>();
        tilesets!.Tilesets.Select(tileset => tileset.TileMatrixSetId).Should().Contain([NztmId, Utm33NorthId]);
    }

    // protects=the served NZTM2000Quad definition is the embedded OGC definition; fails_when=CRS, point of origin, matrix sizes or scale denominators differ beyond 1e-9 relative; no_claim=titles, links or HTML output
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets/{tileMatrixSetId}")]
    public async Task GetTileMatrixSet_Nztm2000Quad_MatchesEmbeddedOgcDefinition()
    {
        var response = await _fixture.Client.GetAsync($"/ogc/tiles/tileMatrixSets/{NztmId}");

        response.Be200Ok();
        using var served = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var source = JsonDocument.Parse(ReadEmbeddedCatalogResource($"{NztmId}.json"));
        served.RootElement.GetProperty("crs").GetString().Should().Be(source.RootElement.GetProperty("crs").GetString());
        AssertTileMatricesMatch(served.RootElement.GetProperty("tileMatrices"), source.RootElement.GetProperty("tileMatrices"));
    }

    // protects=generated south UTM grids advertise the south zone CRS; fails_when=UTM33SWGS84Quad reports a north-zone or template CRS; no_claim=CRS of other zones
    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/tiles/tileMatrixSets/{tileMatrixSetId}")]
    public async Task GetTileMatrixSet_Utm33South_AdvertisesEpsg32733()
    {
        var response = await _fixture.Client.GetAsync($"/ogc/tiles/tileMatrixSets/{Utm33SouthId}");

        response.Be200Ok();
        var definition = await response.Content.ReadFromJsonAsync<TileMatrixSetDefinition>();
        definition!.Crs.Should().Be("http://www.opengis.net/def/crs/EPSG/0/32733");
        definition.Uri.Should().Be($"https://honua.io/def/tms/{Utm33SouthId}");
    }

    private static void AssertTileMatricesMatch(JsonElement served, JsonElement source)
    {
        served.GetArrayLength().Should().Be(source.GetArrayLength());
        foreach (var (servedMatrix, sourceMatrix) in served.EnumerateArray().Zip(source.EnumerateArray()))
        {
            var level = sourceMatrix.GetProperty("id").GetString();
            servedMatrix.GetProperty("id").GetString().Should().Be(level);
            ReadDoubles(servedMatrix, "pointOfOrigin").Should().Equal(ReadDoubles(sourceMatrix, "pointOfOrigin"));
            servedMatrix.GetProperty("matrixWidth").GetInt64().Should().Be(sourceMatrix.GetProperty("matrixWidth").GetInt64());
            servedMatrix.GetProperty("matrixHeight").GetInt64().Should().Be(sourceMatrix.GetProperty("matrixHeight").GetInt64());
            var expectedScale = sourceMatrix.GetProperty("scaleDenominator").GetDouble();
            servedMatrix.GetProperty("scaleDenominator").GetDouble()
                .Should().BeApproximately(expectedScale, expectedScale * ScaleRelativeTolerance, $"level {level}");
        }
    }

    private static double[] ReadDoubles(JsonElement matrix, string property)
        => [.. matrix.GetProperty(property).EnumerateArray().Select(value => value.GetDouble())];

    private static string ReadEmbeddedCatalogResource(string fileName)
    {
        var assembly = typeof(TileMatrixSetJsonLoader).Assembly;
        using var stream = assembly.GetManifestResourceStream($"Honua.Core.Features.Tiles.Catalog.{fileName}")
            ?? throw new InvalidDataException($"Missing embedded catalogue resource {fileName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
