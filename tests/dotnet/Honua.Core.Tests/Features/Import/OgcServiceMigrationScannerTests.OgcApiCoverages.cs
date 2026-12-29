// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcServiceMigrationScannerTests
{
    [UnitTest]
    public async Task ScanSourceAsync_OgcApiCoveragesWithStorageCrsAndExtentCrs_ReportsStorageAsNativeAndSpatialAsExtent()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(_ => CreateOkResponse(OgcApiStorageCrsCollections)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "OGC API Coverages",
            ServiceUrl = "https://coverages.example.com",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "dem-utm32").Subject;
        resource.SpatialReferences.Should().ContainSingle(sr =>
            sr.Role == "native" &&
            sr.SourceValue == "http://www.opengis.net/def/crs/EPSG/0/25832" &&
            sr.Srid == 25832);
        resource.SpatialReferences.Should().ContainSingle(sr =>
            sr.Role == "extent" &&
            sr.SourceValue == "http://www.opengis.net/def/crs/OGC/1.3/CRS84");
    }

    [UnitTest]
    public async Task ScanSourceAsync_OgcApiCoveragesWithNullExtentOrSpatial_DoesNotAbortSiblingCollections()
    {
        using var httpClient = new HttpClient(new DelegateHttpHandler(_ => CreateOkResponse(OgcApiNullExtentCollections)));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "OGC API Coverages",
            ServiceUrl = "https://coverages.example.com",
            TimeoutSeconds = 10
        });

        artifact.ScanCompleteness.Status.Should().Be("complete");
        artifact.Resources.Select(r => r.Name).Should().BeEquivalentTo(["null-extent", "null-spatial", "valid-coverage"]);
        var validResource = artifact.Resources.Single(r => r.Name == "valid-coverage");
        var axes = artifact.ExternalDependencies
            .Where(d => d.Kind == "coverage-axis" && d.ResourceId == validResource.Id)
            .ToArray();
        AssertAxisBounds(axes, "x", ("-10", "20"));
        AssertAxisBounds(axes, "y", ("40", "60"));
    }

    private const string OgcApiStorageCrsCollections = """
        {
          "title": "Projected Coverages",
          "collections": [
            {
              "id": "dem-utm32",
              "title": "DEM UTM32",
              "itemType": "coverage",
              "storageCrs": "http://www.opengis.net/def/crs/EPSG/0/25832",
              "crs": [
                "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
                "http://www.opengis.net/def/crs/EPSG/0/25832"
              ],
              "extent": {
                "spatial": {
                  "bbox": [[6.0, 47.0, 12.0, 55.0]],
                  "crs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
                }
              },
              "links": [
                { "rel": "coverage", "href": "https://coverages.example.com/collections/dem-utm32/coverage", "type": "image/tiff; application=geotiff" }
              ]
            }
          ]
        }
        """;

    private const string OgcApiNullExtentCollections = """
        {
          "title": "Mixed Extent Coverages",
          "collections": [
            {
              "id": "null-extent",
              "title": "Null Extent",
              "extent": null,
              "links": [
                { "rel": "coverage", "href": "https://coverages.example.com/collections/null-extent/coverage", "type": "image/tiff" }
              ]
            },
            {
              "id": "null-spatial",
              "title": "Null Spatial",
              "extent": { "spatial": null },
              "links": [
                { "rel": "coverage", "href": "https://coverages.example.com/collections/null-spatial/coverage", "type": "image/tiff" }
              ]
            },
            {
              "id": "valid-coverage",
              "title": "Valid Coverage",
              "storageCrs": "http://www.opengis.net/def/crs/EPSG/0/4326",
              "extent": {
                "spatial": {
                  "bbox": [[-10, 40, 20, 60]],
                  "crs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
                }
              },
              "links": [
                { "rel": "coverage", "href": "https://coverages.example.com/collections/valid-coverage/coverage", "type": "image/tiff" }
              ]
            }
          ]
        }
        """;
}
