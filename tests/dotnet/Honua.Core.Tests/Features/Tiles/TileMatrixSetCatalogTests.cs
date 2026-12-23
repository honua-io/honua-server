// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Tiles;

public class TileMatrixSetCatalogTests
{
    private static readonly TileMatrixSetOptionsValidator Validator = new();

    // protects=an unconfigured registry holds only the two built-in grids; fails_when=a catalogue grid is registered without being named in TileMatrixSets:Catalog; no_claim=what each protocol advertises
    [Trait("Tier", "Fast")]
    [Fact]
    public void Catalog_DefaultEmpty_LeavesOnlyTwoBuiltInGridsets()
    {
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions());

        registry.All.Select(e => e.Id).Should().Equal("WebMercatorQuad", "WorldCRS84Quad");
    }

    // protects=the wildcard registers every embedded catalogue grid and each passes startup validation; fails_when=a catalogue resource is missing, invalid or slow to load; no_claim=that a tile renders in any of these grids
    [Trait("Tier", "Fast")]
    [Fact]
    public void Catalog_Wildcard_LoadsAll129DefinitionsAndPassesValidator()
    {
        TileMatrixSetJsonLoader.CatalogIds.Should().HaveCount(129);
        var options = new TileMatrixSetDefinitionOptions { Catalog = ["*"] };

        Validator.Validate(Options.DefaultName, options).Succeeded.Should().BeTrue();
        var stopwatch = Stopwatch.StartNew();
        var registry = new TileMatrixSetRegistry(options);
        stopwatch.Stop();

        registry.All.Should().HaveCount(2 + 129);
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(200);

        foreach (var id in TileMatrixSetJsonLoader.CatalogIds)
        {
            var definition = TileMatrixSetJsonLoader.CatalogDefinitions[id];
            var pixelSize = TileMatrixSetJsonLoader.CatalogPixelSizes[id];
            var failures = TileMatrixSetOptionsValidator.ValidateDefinition(definition, id, pixelSize);
            failures.Should().BeEmpty($"catalogue entry '{id}' must pass validation");
        }
    }

    // protects=naming catalogue ids registers those grids only, with x/y origins whatever the axis order of the CRS; fails_when=an unnamed grid is registered or a north-first origin is not swapped; no_claim=the origins of catalogue grids outside this sample
    [Trait("Tier", "Fast")]
    [Fact]
    public void Catalog_SelectedIds_RegistersOnlyRequestedGridsWithExpectedAxisOrder()
    {
        var options = new TileMatrixSetDefinitionOptions
        {
            Catalog = ["NZTM2000Quad", "UTM33NWGS84Quad", "WGS1984Quad", "EuropeanETRS89_LAEAQuad"]
        };
        var registry = new TileMatrixSetRegistry(options);

        registry.All.Select(e => e.Id).Should().Equal(
            "WebMercatorQuad",
            "WorldCRS84Quad",
            "NZTM2000Quad",
            "UTM33NWGS84Quad",
            "WGS1984Quad",
            "EuropeanETRS89_LAEAQuad");

        registry.TryGetGeometry("NZTM2000Quad", maxLevel: 5, out var nztm).Should().BeTrue();
        nztm!.Srid.Should().Be(2193);
        nztm.TopLeftX.Should().BeApproximately(-3260586.7284, 1e-4);
        nztm.TopLeftY.Should().BeApproximately(10438190.1652, 1e-4);

        registry.TryGetGeometry("WGS1984Quad", maxLevel: 5, out var wgs).Should().BeTrue();
        wgs!.Srid.Should().Be(4326);
        wgs.IsGeographic.Should().BeTrue();
        wgs.TopLeftX.Should().Be(-180.0);
        wgs.TopLeftY.Should().Be(90.0);

        registry.TryGetGeometry("EuropeanETRS89_LAEAQuad", maxLevel: 5, out var laea).Should().BeTrue();
        laea!.Srid.Should().Be(3035);
        laea.TopLeftX.Should().Be(2000000.0);
        laea.TopLeftY.Should().Be(5500000.0);
    }

    // protects=generated UTM grids carry the zone's SRID and the southern false northing; fails_when=a zone maps to the wrong SRID or a south zone keeps the northern origin; no_claim=coverage of the zone, which the PROJ-backed coverage test checks
    [Trait("Tier", "Fast")]
    [Fact]
    public void Catalog_UtmSouthZone_AppliesFalseNorthingAndZoneSrid()
    {
        var options = new TileMatrixSetDefinitionOptions
        {
            Catalog = ["UTM31WGS84Quad", "UTM33NWGS84Quad", "UTM33SWGS84Quad"]
        };
        var registry = new TileMatrixSetRegistry(options);

        registry.TryGetGeometry("UTM31WGS84Quad", maxLevel: 5, out var template).Should().BeTrue();
        registry.TryGetGeometry("UTM33NWGS84Quad", maxLevel: 5, out var north).Should().BeTrue();
        registry.TryGetGeometry("UTM33SWGS84Quad", maxLevel: 5, out var south).Should().BeTrue();

        north!.Srid.Should().Be(32633);
        north.TopLeftX.Should().Be(template!.TopLeftX);
        north.TopLeftY.Should().Be(template.TopLeftY);

        south!.Srid.Should().Be(32733);
        south.TopLeftX.Should().Be(template.TopLeftX);
        south.TopLeftY.Should().BeApproximately(template.TopLeftY + 10_000_000.0, 1e-6);
    }

    // protects=startup refuses an id that is not in the catalogue and names it; fails_when=an unknown id is ignored or the message omits it; no_claim=ids that differ only in case
    [Trait("Tier", "Fast")]
    [Fact]
    public void Validator_UnknownCatalogId_FailsWithClearMessage()
    {
        var options = new TileMatrixSetDefinitionOptions { Catalog = ["DoesNotExistQuad"] };

        var result = Validator.Validate(Options.DefaultName, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("DoesNotExistQuad");
    }

    // protects=startup refuses a grid typed in configuration that takes a catalogue id; fails_when=the grid silently replaces the catalogue one; no_claim=grids supplied as JSON files, covered separately
    [Trait("Tier", "Fast")]
    [Fact]
    public void Validator_CustomIdCollidingWithCatalog_NamesBoth()
    {
        var options = new TileMatrixSetDefinitionOptions
        {
            Custom =
            [
                new CustomTileMatrixSet
                {
                    Id = "NZTM2000Quad",
                    Crs = "http://www.opengis.net/def/crs/EPSG/0/2193",
                    Srid = 2193,
                    TopLeftCorner = [0, 1000000],
                    Levels = [new TileMatrixLevel { Id = 0, ScaleDenominator = 1000000, CellSize = 280, MatrixWidth = 1, MatrixHeight = 1 }],
                }
            ]
        };

        var result = Validator.Validate(Options.DefaultName, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("NZTM2000Quad").And.Contain("catalogue");
    }

    private const string ValidCustomJson = """
        {
          "id": "TestAlbersQuad",
          "title": "Test Albers",
          "crs": "http://www.opengis.net/def/crs/EPSG/0/102007",
          "orderedAxes": ["E", "N"],
          "tileMatrices": [
            {
              "id": "0",
              "scaleDenominator": 4000000,
              "cellSize": 1120,
              "pointOfOrigin": [-200000, 2400000],
              "tileWidth": 256,
              "tileHeight": 256,
              "matrixWidth": 1,
              "matrixHeight": 1
            }
          ]
        }
        """;

    private const string VariableWidthJson = """
        {
          "id": "VariableGrid",
          "crs": "http://www.opengis.net/def/crs/EPSG/0/4326",
          "orderedAxes": ["Lat", "Lon"],
          "tileMatrices": [
            {
              "id": "0",
              "scaleDenominator": 279541132.014358,
              "cellSize": 0.703125,
              "pointOfOrigin": [90, -180],
              "tileWidth": 256,
              "tileHeight": 256,
              "matrixWidth": 2,
              "matrixHeight": 1,
              "variableMatrixWidths": [{ "coalesce": 2, "minTileRow": 0, "maxTileRow": 0 }]
            }
          ]
        }
        """;

    // protects=an operator's JSON grid passes validation and is served by its id; fails_when=a valid OGC definition is rejected or not registered; no_claim=the tiles rendered in that grid
    [Trait("Tier", "Fast")]
    [Fact]
    public void CustomJsonFiles_ValidFile_RegistersAndValidates()
    {
        var tempDir = Directory.CreateTempSubdirectory("honua-tms-test-");
        try
        {
            var validPath = Path.Join(tempDir.FullName, "custom.json");
            File.WriteAllText(validPath, ValidCustomJson);
            var validOptions = new TileMatrixSetDefinitionOptions { CustomJsonFiles = [validPath] };

            Validator.Validate(Options.DefaultName, validOptions).Succeeded.Should().BeTrue();
            new TileMatrixSetRegistry(validOptions).IsSupported("TestAlbersQuad").Should().BeTrue();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // protects=startup refuses an operator's JSON grid that takes a catalogue id, even when that grid is not opted in; fails_when=the file silently replaces the catalogue grid or the message omits the setting or the id; no_claim=two JSON files that share an id
    [Trait("Tier", "Fast")]
    [Fact]
    public void CustomJsonFiles_IdCollidingWithCatalog_NamesTheSettingAndTheCatalogueGrid()
    {
        var tempDir = Directory.CreateTempSubdirectory("honua-tms-test-");
        try
        {
            var path = Path.Join(tempDir.FullName, "colliding.json");
            File.WriteAllText(path, ValidCustomJson.Replace("TestAlbersQuad", "nztm2000quad", StringComparison.Ordinal));

            var result = Validator.Validate(
                Options.DefaultName, new TileMatrixSetDefinitionOptions { CustomJsonFiles = [path] });

            result.Failed.Should().BeTrue();
            result.FailureMessage.Should().Contain("CustomJsonFiles[0]").And.Contain("catalogue tile matrix set 'NZTM2000Quad'");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // protects=startup refuses a missing file and a grid with variable matrix widths; fails_when=either loads, or the unsupported member is not named; no_claim=other unsupported members of the OGC encoding
    [Trait("Tier", "Fast")]
    [Fact]
    public void CustomJsonFiles_MissingOrVariableMatrixWidths_FailsValidation()
    {
        var tempDir = Directory.CreateTempSubdirectory("honua-tms-test-");
        try
        {
            var variablePath = Path.Join(tempDir.FullName, "variable.json");
            File.WriteAllText(variablePath, VariableWidthJson);

            var missingOptions = new TileMatrixSetDefinitionOptions { CustomJsonFiles = [Path.Join(tempDir.FullName, "missing.json")] };
            Validator.Validate(Options.DefaultName, missingOptions).Failed.Should().BeTrue();

            var variableOptions = new TileMatrixSetDefinitionOptions { CustomJsonFiles = [variablePath] };
            var variableResult = Validator.Validate(Options.DefaultName, variableOptions);
            variableResult.Failed.Should().BeTrue();
            variableResult.FailureMessage.Should().Contain("variableMatrixWidths");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // protects=a latitude-first catalogue grid keeps its declared axis order; fails_when=the axes are dropped or its corner is not swapped; no_claim=how a protocol document prints the corner
    [Trait("Tier", "Fast")]
    [Fact]
    public void CatalogDefinition_Wgs1984Quad_PreservesOrderedAxes()
    {
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions { Catalog = ["WGS1984Quad"] });

        registry.TryGet("WGS1984Quad", out var entry).Should().BeTrue();
        entry!.OrderedAxes.Should().Equal("Lat", "Lon");
        TileMatrixSetJsonLoader.ShouldSwapAxes(entry.OrderedAxes).Should().BeTrue();
    }

    // protects=a file whose levels disagree on tile size or origin is refused; fails_when=one level's value is applied to every level; no_claim=files whose matrix sizes are inconsistent
    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DifferingTileDimensionsOrOrigins_ThrowsInvalidDataException()
    {
        const string differingTileSize = """
            {
              "id": "BadSize",
              "crs": "http://www.opengis.net/def/crs/EPSG/0/3857",
              "tileMatrices": [
                { "id": "0", "scaleDenominator": 1000, "cellSize": 1, "pointOfOrigin": [0, 10], "tileWidth": 256, "tileHeight": 256, "matrixWidth": 1, "matrixHeight": 1 },
                { "id": "1", "scaleDenominator": 500, "cellSize": 0.5, "pointOfOrigin": [0, 10], "tileWidth": 512, "tileHeight": 256, "matrixWidth": 2, "matrixHeight": 2 }
              ]
            }
            """;
        const string differingOrigin = """
            {
              "id": "BadOrigin",
              "crs": "http://www.opengis.net/def/crs/EPSG/0/3857",
              "tileMatrices": [
                { "id": "0", "scaleDenominator": 1000, "cellSize": 1, "pointOfOrigin": [0, 10], "tileWidth": 256, "tileHeight": 256, "matrixWidth": 1, "matrixHeight": 1 },
                { "id": "1", "scaleDenominator": 500, "cellSize": 0.5, "pointOfOrigin": [5, 10], "tileWidth": 256, "tileHeight": 256, "matrixWidth": 2, "matrixHeight": 2 }
              ]
            }
            """;

        FluentActions.Invoking(() => TileMatrixSetJsonLoader.Parse(differingTileSize, "bad-size.json"))
            .Should().Throw<InvalidDataException>().WithMessage("*tile dimensions*");
        FluentActions.Invoking(() => TileMatrixSetJsonLoader.Parse(differingOrigin, "bad-origin.json"))
            .Should().Throw<InvalidDataException>().WithMessage("*pointOfOrigin*");
    }
}
