// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Xunit;

namespace Honua.Protocols.OgcClassic.UnitTests.Source.Wfs20;

[Trait("Tier", "Fast")]
public sealed class Wfs20BinaryOutputFormatTests
{
    [Theory]
    [InlineData("shape-zip", Wfs20Utilities.OutputFormats.Shapefile)]
    [InlineData("SHAPEFILE", Wfs20Utilities.OutputFormats.Shapefile)]
    [InlineData("shp", Wfs20Utilities.OutputFormats.Shapefile)]
    [InlineData("application/x-shapefile", Wfs20Utilities.OutputFormats.Shapefile)]
    [InlineData("geopackage", Wfs20Utilities.OutputFormats.GeoPackage)]
    [InlineData("GPKG", Wfs20Utilities.OutputFormats.GeoPackage)]
    [InlineData("application/geopackage+sqlite3", Wfs20Utilities.OutputFormats.GeoPackage)]
    [InlineData("flatgeobuf", Wfs20Utilities.OutputFormats.FlatGeobuf)]
    [InlineData("FGB", Wfs20Utilities.OutputFormats.FlatGeobuf)]
    [InlineData("application/flatgeobuf", Wfs20Utilities.OutputFormats.FlatGeobuf)]
    public void NormalizeOutputFormat_BinaryAliases_MapToCanonicalMediaType(string input, string expected)
    {
        Wfs20Utilities.OutputFormats.NormalizeOutputFormat(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("gml", Wfs20Utilities.OutputFormats.Gml32)]
    [InlineData("geojson", Wfs20Utilities.OutputFormats.GeoJson)]
    [InlineData("csv", Wfs20Utilities.OutputFormats.Csv)]
    [InlineData("json", Wfs20Utilities.OutputFormats.Json)]
    [InlineData("application/x-unknown-format", "application/x-unknown-format")]
    public void NormalizeOutputFormat_ExistingAndUnknownFormats_AreUnchanged(string input, string expected)
    {
        Wfs20Utilities.OutputFormats.NormalizeOutputFormat(input).Should().Be(expected);
    }

    [Fact]
    public void OutputFormatsAll_AdvertisesBinaryAndExistingFormats()
    {
        Wfs20Utilities.OutputFormats.All.Should().Contain(
        [
            Wfs20Utilities.OutputFormats.Gml32,
            Wfs20Utilities.OutputFormats.Gml32Simplified,
            Wfs20Utilities.OutputFormats.GeoJson,
            Wfs20Utilities.OutputFormats.Csv,
            Wfs20Utilities.OutputFormats.Json,
            Wfs20Utilities.OutputFormats.Shapefile,
            Wfs20Utilities.OutputFormats.GeoPackage,
            Wfs20Utilities.OutputFormats.FlatGeobuf
        ]);
    }
}
