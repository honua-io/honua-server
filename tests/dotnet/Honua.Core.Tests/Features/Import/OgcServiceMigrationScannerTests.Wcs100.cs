// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcServiceMigrationScannerTests
{
    [UnitTest]
    public async Task ScanSourceAsync_Wcs100DescribeCoverage_ExtractsFormatsBoundsAxesAndResolution()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
            CreateOkResponse(request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? Wcs100DescribeCoverage
                : Wcs100Capabilities)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "coverage_0").Subject;
        resource.Title.Should().Be("Elevation Model");
        resource.Compatibility.Code.Should().Be(OgcCoverageMigrationCompatibilityCodes.GeoTiffSupported);
        resource.SpatialReferences.Should().Contain(sr => sr.Role == "native" && sr.Srid == 32611);
        artifact.ExternalDependencies.Should().Contain(d =>
            d.Kind == "coverage-output-format" && d.Name == "GeoTIFF" && d.DependencyType == "geotiff");

        var axes = artifact.ExternalDependencies.Where(d => d.Kind == "coverage-axis").ToArray();
        AssertAxisBounds(axes, "x", ("200000", "300000"));
        AssertAxisBounds(axes, "y", ("3760000", "3870000"));
        axes.Single(a => a.Name == "x").Metadata["resolution"].Should().Be("100");
        axes.Single(a => a.Name == "y").Metadata["resolution"].Should().Be("100");
    }

    [UnitTest]
    public async Task ScanSourceAsync_Wcs100DescribeCoverageWithNativeFormatOnlyAndFractionalOffset_ExtractsFormatAndResolution()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
            CreateOkResponse(request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? Wcs100FractionalDescribeCoverage
                : Wcs100Capabilities)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "coverage_0").Subject;
        resource.Compatibility.Code.Should().Be(OgcCoverageMigrationCompatibilityCodes.GeoTiffSupported);
        var axes = artifact.ExternalDependencies.Where(d => d.Kind == "coverage-axis").ToArray();
        AssertAxisBounds(axes, "Long", ("-120.5", "-119.5"));
        AssertAxisBounds(axes, "Lat", ("34.0", "35.0"));
        axes.Single(a => a.Name == "Long").Metadata["resolution"].Should().Be("0.25");
        axes.Single(a => a.Name == "Lat").Metadata["resolution"].Should().Be("0.5");
    }

    [UnitTest]
    public async Task ScanSourceAsync_Wcs100DescribeCoverageWithMultipleEnvelopes_SelectsEnvelopeMatchingGridCrs()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
            CreateOkResponse(request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? Wcs100TwoEnvelopeDescribeCoverage
                : Wcs100Capabilities)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "coverage_0").Subject;
        resource.SpatialReferences.Where(sr => sr.Role == "native")
            .Should().ContainSingle().Which.Srid.Should().Be(32611);

        var axes = artifact.ExternalDependencies.Where(d => d.Kind == "coverage-axis").ToArray();
        AssertAxisBounds(axes, "x", ("200000", "300000"));
        AssertAxisBounds(axes, "y", ("3760000", "3870000"));
        axes.Single(a => a.Name == "x").Metadata["resolution"].Should().Be("30");
        axes.Single(a => a.Name == "y").Metadata["resolution"].Should().Be("30");
    }

    [UnitTest]
    public async Task ScanSourceAsync_Wcs100ProjectedCoverageWithOnlyLonLatEnvelope_LeavesBoundsAndResolutionEmpty()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(request =>
            CreateOkResponse(request.RequestUri!.Query.Contains("DescribeCoverage", StringComparison.OrdinalIgnoreCase)
                ? Wcs100ProjectedLonLatOnlyDescribeCoverage
                : Wcs100Capabilities)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WCS",
            ServiceUrl = "https://example.com/geoserver/wcs",
            Version = "1.0.0",
            TimeoutSeconds = 10
        });

        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "coverage_0").Subject;
        resource.SpatialReferences.Where(sr => sr.Role == "native")
            .Should().ContainSingle().Which.Srid.Should().Be(32611);

        var axes = artifact.ExternalDependencies.Where(d => d.Kind == "coverage-axis").ToArray();
        axes.Select(a => a.Name).Should().BeEquivalentTo(["x", "y"]);
        foreach (var axis in axes)
        {
            axis.Metadata.Should().NotContainKey("lowerBound");
            axis.Metadata.Should().NotContainKey("upperBound");
            axis.Metadata.Should().NotContainKey("resolution");
        }
    }

    private const string Wcs100Capabilities = """
        <wcs:WCS_Capabilities xmlns:wcs="http://www.opengis.net/wcs" version="1.0.0">
          <wcs:Service><wcs:name>Honua WCS 1.0.0</wcs:name><wcs:label>Honua WCS 1.0.0</wcs:label></wcs:Service>
          <wcs:ContentMetadata>
            <wcs:CoverageOfferingBrief><wcs:name>coverage_0</wcs:name><wcs:label>Elevation Model</wcs:label></wcs:CoverageOfferingBrief>
          </wcs:ContentMetadata>
        </wcs:WCS_Capabilities>
        """;

    private const string Wcs100DescribeCoverage = """
        <wcs:CoverageDescription xmlns:wcs="http://www.opengis.net/wcs" xmlns:gml="http://www.opengis.net/gml" version="1.0.0" updateSequence="0">
          <wcs:CoverageOffering>
            <wcs:description>Digital elevation model</wcs:description>
            <wcs:name>coverage_0</wcs:name>
            <wcs:label>Elevation Model</wcs:label>
            <wcs:lonLatEnvelope srsName="urn:ogc:def:crs:OGC:1.3:CRS84">
              <gml:pos>-120.5 34.0</gml:pos>
              <gml:pos>-119.5 35.0</gml:pos>
            </wcs:lonLatEnvelope>
            <wcs:domainSet>
              <wcs:spatialDomain>
                <gml:Envelope srsName="EPSG:32611">
                  <gml:pos>200000 3760000</gml:pos>
                  <gml:pos>300000 3870000</gml:pos>
                </gml:Envelope>
                <gml:RectifiedGrid dimension="2" srsName="EPSG:32611">
                  <gml:limits><gml:GridEnvelope><gml:low>0 0</gml:low><gml:high>999 1099</gml:high></gml:GridEnvelope></gml:limits>
                  <gml:axisName>x</gml:axisName>
                  <gml:axisName>y</gml:axisName>
                  <gml:origin><gml:pos>200000 3870000</gml:pos></gml:origin>
                  <gml:offsetVector>100 0</gml:offsetVector>
                  <gml:offsetVector>0 -100</gml:offsetVector>
                </gml:RectifiedGrid>
              </wcs:spatialDomain>
            </wcs:domainSet>
            <wcs:supportedCRSs><wcs:requestResponseCRSs>EPSG:32611</wcs:requestResponseCRSs></wcs:supportedCRSs>
            <wcs:supportedFormats nativeFormat="GeoTIFF">
              <wcs:formats>GeoTIFF</wcs:formats>
              <wcs:formats>image/tiff</wcs:formats>
            </wcs:supportedFormats>
          </wcs:CoverageOffering>
        </wcs:CoverageDescription>
        """;

    private const string Wcs100FractionalDescribeCoverage = """
        <wcs:CoverageDescription xmlns:wcs="http://www.opengis.net/wcs" xmlns:gml="http://www.opengis.net/gml" version="1.0.0">
          <wcs:CoverageOffering>
            <wcs:name>coverage_0</wcs:name>
            <wcs:label>Fractional Grid</wcs:label>
            <wcs:domainSet>
              <wcs:spatialDomain>
                <gml:Envelope srsName="EPSG:4326">
                  <gml:pos>-120.5 34.0</gml:pos>
                  <gml:pos>-119.5 35.0</gml:pos>
                </gml:Envelope>
                <gml:RectifiedGrid dimension="2" srsName="EPSG:4326">
                  <gml:axisName>Long</gml:axisName>
                  <gml:axisName>Lat</gml:axisName>
                  <gml:offsetVector>0.25 0</gml:offsetVector>
                  <gml:offsetVector>0 -0.5</gml:offsetVector>
                </gml:RectifiedGrid>
              </wcs:spatialDomain>
            </wcs:domainSet>
            <wcs:supportedFormats nativeFormat="GeoTIFF" />
          </wcs:CoverageOffering>
        </wcs:CoverageDescription>
        """;

    private const string Wcs100TwoEnvelopeDescribeCoverage = """
        <wcs:CoverageDescription xmlns:wcs="http://www.opengis.net/wcs" xmlns:gml="http://www.opengis.net/gml" version="1.0.0">
          <wcs:CoverageOffering>
            <wcs:name>coverage_0</wcs:name>
            <wcs:label>Multi-Envelope Elevation</wcs:label>
            <wcs:domainSet>
              <wcs:spatialDomain>
                <gml:Envelope srsName="EPSG:4326">
                  <gml:pos>-120.5 34.0</gml:pos>
                  <gml:pos>-119.5 35.0</gml:pos>
                </gml:Envelope>
                <gml:Envelope srsName="EPSG:32611">
                  <gml:pos>200000 3760000</gml:pos>
                  <gml:pos>300000 3870000</gml:pos>
                </gml:Envelope>
                <gml:RectifiedGrid dimension="2" srsName="EPSG:32611">
                  <gml:axisName>x</gml:axisName>
                  <gml:axisName>y</gml:axisName>
                  <gml:offsetVector>30 0</gml:offsetVector>
                  <gml:offsetVector>0 -30</gml:offsetVector>
                </gml:RectifiedGrid>
              </wcs:spatialDomain>
            </wcs:domainSet>
            <wcs:supportedCRSs>
              <wcs:nativeCRSs>EPSG:32611</wcs:nativeCRSs>
              <wcs:requestResponseCRSs>EPSG:4326 EPSG:32611</wcs:requestResponseCRSs>
            </wcs:supportedCRSs>
            <wcs:supportedFormats nativeFormat="GeoTIFF" />
          </wcs:CoverageOffering>
        </wcs:CoverageDescription>
        """;

    private const string Wcs100ProjectedLonLatOnlyDescribeCoverage = """
        <wcs:CoverageDescription xmlns:wcs="http://www.opengis.net/wcs" xmlns:gml="http://www.opengis.net/gml" version="1.0.0">
          <wcs:CoverageOffering>
            <wcs:name>coverage_0</wcs:name>
            <wcs:label>Projected LonLat Only</wcs:label>
            <wcs:lonLatEnvelope srsName="urn:ogc:def:crs:OGC:1.3:CRS84">
              <gml:pos>-120.5 34.0</gml:pos>
              <gml:pos>-119.5 35.0</gml:pos>
            </wcs:lonLatEnvelope>
            <wcs:domainSet>
              <wcs:spatialDomain>
                <gml:RectifiedGrid dimension="2" srsName="EPSG:32611">
                  <gml:axisName>x</gml:axisName>
                  <gml:axisName>y</gml:axisName>
                  <gml:offsetVector>30 0</gml:offsetVector>
                  <gml:offsetVector>0 -30</gml:offsetVector>
                </gml:RectifiedGrid>
              </wcs:spatialDomain>
            </wcs:domainSet>
            <wcs:supportedCRSs>
              <wcs:requestResponseCRSs>EPSG:32611</wcs:requestResponseCRSs>
            </wcs:supportedCRSs>
            <wcs:supportedFormats nativeFormat="GeoTIFF" />
          </wcs:CoverageOffering>
        </wcs:CoverageDescription>
        """;
}
