// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.GeometryService.Services;

namespace Honua.Protocols.GeoServices.UnitTests.Source.GeometryService;

public sealed class GeometryServiceRequestParserTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("10,NaN")]
    [InlineData("10,Infinity")]
    [InlineData("10,-Infinity")]
    public void ParseDoubleArray_NonFiniteCommaSeparatedValues_ReturnsError(string raw)
    {
        var (values, error) = GeometryServiceRequestParser.ParseDoubleArray(raw);

        values.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseDoubleArray_FiniteValues_Succeeds()
    {
        var (csvValues, csvError) = GeometryServiceRequestParser.ParseDoubleArray("10, 25.5, -5");
        csvError.Should().BeNull();
        csvValues.Should().Equal(10d, 25.5d, -5d);

        var (jsonValues, jsonError) = GeometryServiceRequestParser.ParseDoubleArray("[10, 25.5, -5]");
        jsonError.Should().BeNull();
        jsonValues.Should().Equal(10d, 25.5d, -5d);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkid":"4326; DROP TABLE spatial_ref_sys--"}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkt":"'; DROP TABLE spatial_ref_sys--"}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkt":"GEOGCS[\"WGS 84\"]; DROP TABLE spatial_ref_sys--"}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkid":-1}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":"4326; DROP TABLE spatial_ref_sys--"}]}""")]
    public void ParseGeometries_HostileEmbeddedSpatialReferenceInjection_ReturnsError(string raw)
    {
        var (geometries, _, error) = GeometryServiceRequestParser.ParseGeometries(raw, 10, 10_000);

        geometries.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
        error.Should().NotContain("DROP TABLE");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"x":0,"y":0,"spatialReference":{"wkt":"'; DROP TABLE spatial_ref_sys--"}}""")]
    [InlineData("""{"x":0,"y":0,"spatialReference":{"wkid":"4326; DROP TABLE spatial_ref_sys--"}}""")]
    public void ParseSingleGeometry_HostileEmbeddedSpatialReferenceInjection_ReturnsError(string raw)
    {
        var (geometry, error) = GeometryServiceRequestParser.ParseSingleGeometry(raw);

        geometry.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
        error.Should().NotContain("DROP TABLE");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseGeometries_ShortFormPointList_ParsesAllPairs()
    {
        var (geometries, geometryType, error) = GeometryServiceRequestParser.ParseGeometries("-122.5,37.5,-121.25,38.0", 10, 10_000);

        error.Should().BeNull();
        geometryType.Should().Be("esriGeometryPoint");
        geometries.Should().Equal(
            """{"x":-122.5,"y":37.5}""",
            """{"x":-121.25,"y":38}""");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseGeometries_ShortFormPointListExceedingMaxCount_ReturnsError()
    {
        var (geometries, geometryType, error) = GeometryServiceRequestParser.ParseGeometries("1,2,3,4,5,6", 2, 10_000);

        geometries.Should().BeEmpty();
        geometryType.Should().Be("esriGeometryPoint");
        error.Should().Contain("maximum of 2");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkt":"PROJCRS[\"WGS 84 / UTM zone 29N\",AREA[\"Côte D'Ivoire\"],REMARK[\"a; b\"],ID[\"EPSG\",32629]]"}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkt":"PROJECTEDCRS[\"ETRS89 / UTM zone 32N\",ID[\"EPSG\",25832]]"}}]}""")]
    [InlineData("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0,"spatialReference":{"wkt":"GEOGRAPHICCRS[\"WGS 84\",ID[\"EPSG\",4326]]"}}]}""")]
    public void ParseGeometries_ValidWkt2AndQuotedPunctuation_Succeeds(string raw)
    {
        var (geometries, _, error) = GeometryServiceRequestParser.ParseGeometries(raw, 10, 10_000);

        error.Should().BeNull();
        geometries.Should().ContainSingle();
    }
}
