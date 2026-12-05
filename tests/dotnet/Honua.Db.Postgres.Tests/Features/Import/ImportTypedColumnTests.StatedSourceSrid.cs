// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_StatedSourceSridDisagreesWithThePrj_WarnsNamingBothCoordinateSystems()
    {
        var shapefile = StatePlaneZone3Shapefile();

        var imported = await TryImportAsync(new ImportSource("neighbour_zone", "parcels.zip", shapefile) { SourceSrid = 2226 });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.Warnings.Should().ContainSingle(warning => warning.StartsWith(
            "sourceSrid 2226 was used, but the file declares EPSG:2227.", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_StatedSourceSridMatchesThePrj_DoesNotWarn()
    {
        var shapefile = StatePlaneZone3Shapefile();

        var imported = await TryImportAsync(new ImportSource("same_zone", "parcels.zip", shapefile) { SourceSrid = 2227 });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.Warnings.Should().NotContain(warning => warning.Contains("the file declares", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_StatedSourceSridDisagreesWithTheGeoJsonCrsMember_Warns()
    {
        var geoJson = System.Text.Encoding.UTF8.GetBytes("""
            {"type":"FeatureCollection","crs":{"type":"name","properties":{"name":"EPSG:2227"}},"features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[6000000,2100000]},"properties":{"name":"parcel"}}]}
            """);

        var imported = await TryImportAsync(new ImportSource("neighbour_zone_geojson", "parcels.geojson", geoJson) { SourceSrid = 2226 });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.Warnings.Should().ContainSingle(warning => warning.StartsWith(
            "sourceSrid 2226 was used, but the file declares EPSG:2227.", StringComparison.Ordinal));
    }

    private static byte[] StatePlaneZone3Shapefile()
    {
        using var zip = new MemoryStream(CreateShapefileZip([new Feature(
            new Point(6_000_000, 2_100_000), new AttributesTable { { "name", "parcel" } })]));
        return ReplacePrj(zip, EsriProjectedPrj.CaliforniaZone3FtUs);
    }
}
