// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string WgsDefaultWarning = "No coordinate system was declared, so the coordinates were read as WGS 84";

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("data.csv", "name,lon,lat\nAlpha,-157.8,21.3\nBravo,-157.9,21.4\n")]
    [InlineData("data.csv", "name,latitude,longitude\nAlpha,21.3,-157.8\n")]
    [InlineData("data.csv", "name,wkt\nAlpha,POINT (-157.8 21.3)\n")]
    [InlineData("data.tsv", "name\tlon\tlat\nAlpha\t-157.8\t21.3\n")]
    [InlineData("data.txt", "name,lon,lat\nAlpha,-157.8,21.3\n")]
    public async Task ImportFileAsync_LongitudeLatitudeTextWithoutSourceSrid_DefaultsToWgs84WithAWarning(string fileName, string text)
    {
        var imported = await TryImportAsync(new ImportSource("no_srid", fileName, Encoding.UTF8.GetBytes(text)) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.SourceSrid.Should().Be(4326);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith(WgsDefaultWarning, StringComparison.Ordinal));
        (await ReadPointsAsync(imported)).First().Should().Be((-157.8, 21.3));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_TableWithoutCoordinatesOrSourceSrid_Imports()
    {
        var imported = await TryImportAsync(new ImportSource("plain", "plain.csv", Encoding.UTF8.GetBytes("name,value\nA,1\nB,2\n")) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ProjectedCoordinatesWithoutSourceSrid_AreRefusedWithHowToSupplyOne()
    {
        var csv = "name,x,y\nA,6000000.5,2100000.25\n";

        var imported = await TryImportAsync(new ImportSource("feet", "feet.csv", Encoding.UTF8.GetBytes(csv)) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridRequired);
        imported.Result.ErrorMessage.Should().Contain("(6000000.5, 2100000.25)").And.Contain("sourceSrid");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ImpossibleRowAfterAThousandDegreeRows_IsRejectedAndTheRestReadAsWgs84()
    {
        var csv = new StringBuilder("name,x,y\n");
        for (var row = 0; row < 1_000; row++)
        {
            csv.Append(CultureInfo.InvariantCulture, $"R{row},-157.8,21.3\n");
        }

        csv.Append("Last,6000000.5,2100000.25\n");

        var imported = await TryImportAsync(new ImportSource("late_feet", "late.csv", Encoding.UTF8.GetBytes(csv.ToString())) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.SourceSrid.Should().Be(4326);
        imported.Result.FeatureCount.Should().Be(1_000);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith(WgsDefaultWarning, StringComparison.Ordinal));
        imported.Result.Warnings.Should().NotContain(warning => warning.Contains("projected coordinate system", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CoordinateRowsBesideEwktRows_AreNotLabelledWithTheEwktSrid()
    {
        const string csv = "name,wkt,lon,lat\nA,SRID=2193;POINT (1740000 5420000),,\nB,,174,-41\n";

        var imported = await TryImportAsync(new ImportSource("ewkt_and_columns", "mixed.csv", Encoding.UTF8.GetBytes(csv)) { SourceSrid = null });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorCode.Should().Be(ImportValidationErrorCodes.SourceSridHeterogeneous);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeocodedAddressesWithAProjectedSourceSrid_StayInWgs84WithAWarning()
    {
        var options = new CsvImportOptions
        {
            AddressColumn = "address",
            AddressGeocoder = (_, _) => Task.FromResult<CsvGeocodedAddress?>(new CsvGeocodedAddress(-157.8, 21.3)),
        };
        var csv = Encoding.UTF8.GetBytes("name,address\nA,Honolulu Hale\n");

        var imported = await TryImportAsync(new ImportSource("geocoded", "sites.csv", csv) { SourceSrid = 3857, TargetSrid = 4326, CsvOptions = options });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("sourceSrid 3857 does not apply to geocoded addresses", StringComparison.Ordinal));
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GmlWithEnvelopeCrsOnly_StoresLongitudeFirst()
    {
        const string gml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:sf="http://example.com/sf">
              <gml:boundedBy><gml:Envelope srsName="urn:ogc:def:crs:EPSG::4326"><gml:lowerCorner>21.3 -157.8</gml:lowerCorner><gml:upperCorner>21.3 -157.8</gml:upperCorner></gml:Envelope></gml:boundedBy>
              <gml:featureMember><sf:Site><sf:name>Honolulu</sf:name><sf:geometry><gml:Point><gml:pos>21.3 -157.8</gml:pos></gml:Point></sf:geometry></sf:Site></gml:featureMember>
            </wfs:FeatureCollection>
            """;

        var imported = await TryImportAsync(new ImportSource("gml_envelope", "sites.gml", Encoding.UTF8.GetBytes(gml)) { SourceSrid = null });

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }
}
