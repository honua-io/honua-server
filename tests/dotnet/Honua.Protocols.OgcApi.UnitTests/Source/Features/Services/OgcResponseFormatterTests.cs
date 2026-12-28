// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features.Services;

public class OgcResponseFormatterTests
{
    [UnitTest]
    public void BuildCsvResponse_FormulaField_PrefixesWithSingleQuote()
    {
        // Arrange
        var features = new[]
        {
            CreateFeatureWithName("=SUM(A1:A2)")
        };

        // Act
        var csv = OgcResponseFormatter.BuildCsvResponse(features, ["name"]);

        // Assert
        var row = GetFirstDataRow(csv);
        Assert.True(row.StartsWith("1,'=SUM(A1:A2),", StringComparison.Ordinal), $"Unexpected CSV row: {row}");
    }

    [UnitTest]
    public void BuildCsvResponse_WhitespacePrefixedFormula_PrefixesWithSingleQuote()
    {
        // Arrange
        var features = new[]
        {
            CreateFeatureWithName("   =1+1")
        };

        // Act
        var csv = OgcResponseFormatter.BuildCsvResponse(features, ["name"]);

        // Assert
        var row = GetFirstDataRow(csv);
        Assert.True(row.StartsWith("1,'   =1+1,", StringComparison.Ordinal), $"Unexpected CSV row: {row}");
    }

    [UnitTest]
    public void BuildCsvResponse_NegativeNumericField_DoesNotPrefixSingleQuote()
    {
        // Arrange
        var features = new[]
        {
            CreateFeatureWithName("-42.5")
        };

        // Act
        var csv = OgcResponseFormatter.BuildCsvResponse(features, ["name"]);

        // Assert
        var row = GetFirstDataRow(csv);
        Assert.True(row.StartsWith("1,-42.5,", StringComparison.Ordinal), $"Unexpected CSV row: {row}");
        Assert.DoesNotContain("'-42.5", row, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildCsvResponse_NegativeFormulaLikeField_PrefixesWithSingleQuote()
    {
        // Arrange
        var features = new[]
        {
            CreateFeatureWithName("-SUM(A1:A2)")
        };

        // Act
        var csv = OgcResponseFormatter.BuildCsvResponse(features, ["name"]);

        // Assert
        var row = GetFirstDataRow(csv);
        Assert.True(row.StartsWith("1,'-SUM(A1:A2),", StringComparison.Ordinal), $"Unexpected CSV row: {row}");
    }

    private static string GetFirstDataRow(string csv)
    {
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines.Length >= 2, $"Unexpected CSV payload: {csv}");
        Assert.Equal("id,name,geometry", lines[0]);
        return lines[1];
    }

    private static GeoJsonFeature CreateFeatureWithName(string value)
    {
        return new GeoJsonFeature
        {
            Id = 1,
            Properties = new Dictionary<string, object?>
            {
                ["name"] = value
            }
        };
    }

    [UnitTest]
    public void BuildGmlSingleFeature_UnderCommaDecimalCulture_UsesInvariantCultureAndPreserves3DZ()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var pointFeature = new GeoJsonFeature
            {
                Id = 1,
                Geometry = new SimpleGeoJsonGeometry { Type = "Point", CoordinatesJson = "[-122.4194, 37.7749, 15.5]" },
                Properties = new Dictionary<string, object?>()
            };
            var pointGml = OgcResponseFormatter.BuildGmlSingleFeature(pointFeature);
            pointGml.Should().Contain("<gml:pos srsDimension=\"3\">-122.4194 37.7749 15.5</gml:pos>");
            pointGml.Should().NotContain("-122,4194");

            var lineFeature = new GeoJsonFeature
            {
                Id = 2,
                Geometry = new SimpleGeoJsonGeometry { Type = "LineString", CoordinatesJson = "[[1.5, 2.5, 3.5], [4.5, 5.5, 6.5]]" },
                Properties = new Dictionary<string, object?>()
            };
            var lineGml = OgcResponseFormatter.BuildGmlSingleFeature(lineFeature);
            lineGml.Should().Contain("<gml:posList srsDimension=\"3\">1.5 2.5 3.5 4.5 5.5 6.5</gml:posList>");

            var polygonFeature = new GeoJsonFeature
            {
                Id = 3,
                Geometry = new SimpleGeoJsonGeometry { Type = "Polygon", CoordinatesJson = "[[[0.5, 0.5, 10.25], [1.5, 0.5, 10.25], [1.5, 1.5, 10.25], [0.5, 0.5, 10.25]]]" },
                Properties = new Dictionary<string, object?>()
            };
            var polygonGml = OgcResponseFormatter.BuildGmlSingleFeature(polygonFeature);
            polygonGml.Should().Contain("<gml:posList srsDimension=\"3\">0.5 0.5 10.25 1.5 0.5 10.25 1.5 1.5 10.25 0.5 0.5 10.25</gml:posList>");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [UnitTest]
    public void WriteDirectValue_NonFiniteDoubleAndFloat_WritesJsonNullInsteadOfThrowing()
    {
        var values = new object[]
        {
            double.NaN,
            double.PositiveInfinity,
            double.NegativeInfinity,
            float.NaN,
            float.PositiveInfinity,
            float.NegativeInfinity
        };

        foreach (var value in values)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                OgcFeaturesQueryHandler.WriteDirectValue(writer, value);
            }

            Encoding.UTF8.GetString(buffer.WrittenSpan).Should().Be("null");
        }
    }

    [UnitTest]
    public void WriteRawPointGeometry_NonFiniteCoordinates_WritesJsonNull()
    {
        var invalidPoints = new[]
        {
            RawGeoServicesFeature.Create(1, "{}", double.NaN, 37.7),
            RawGeoServicesFeature.Create(2, "{}", -122.4, double.PositiveInfinity),
            RawGeoServicesFeature.Create(3, "{}", double.NegativeInfinity, 0.0)
        };

        foreach (var feature in invalidPoints)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                OgcFeaturesQueryHandler.WriteRawPointGeometry(writer, feature);
            }

            Encoding.UTF8.GetString(buffer.WrittenSpan).Should().Be("null");
        }
    }

    [UnitTest]
    public void CanUseRawPointGeoJsonFastPath_PointLayerWithHasZ_ReturnsFalseToPreserve3DZ()
    {
        var envelopeFilter = new SpatialFilter
        {
            Geometry = [1, 2, 3],
            SpatialRelationship = SpatialRelationship.Intersects,
            IsSimpleEnvelope = true
        };
        var query = new FeatureQuery { SpatialFilter = envelopeFilter };

        var point3D = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-3d", Name = "points_3d" },
            Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
            Display = new MetadataV2ObjectDisplay { HasZ = true }
        };
        var point2D = point3D with { Display = new MetadataV2ObjectDisplay { HasZ = false } };

        OgcFeaturesQueryHandler.CanUseRawPointGeoJsonFastPath(point3D, query).Should().BeFalse();
        OgcFeaturesQueryHandler.CanUseRawPointGeoJsonFastPath(point2D, query).Should().BeTrue();
    }

    [UnitTest]
    public void BuildHtmlDocument_NonNumericCounts_HtmlEncodesValues()
    {
        var json = """{"type":"FeatureCollection","numberMatched":"<script>x</script>","numberReturned":"<b>2</b>"}""";

        var html = OgcResponseFormatter.BuildHtmlDocument("Test", json);

        html.Should().NotContain("<script>x</script>");
        html.Should().NotContain("<b>2</b>");
        html.Should().Contain("&lt;script&gt;x&lt;/script&gt;");
        html.Should().Contain("&lt;b&gt;2&lt;/b&gt;");
    }

    [UnitTest]
    public void BuildHtmlDocument_UnsafeLinkSchemes_OmitsAnchorElements()
    {
        var json = """
            {
              "type": "FeatureCollection",
              "links": [
                { "href": "javascript:alert(1)", "title": "js" },
                { "href": " data:text/html,<script>alert(1)</script>", "title": "data" },
                { "href": "vbscript:msgbox(1)", "title": "vbs" },
                { "href": "//evil.example/x", "title": "proto" },
                { "href": "https://example.test/ok", "title": "https" },
                { "href": "/ogc/features/collections/a/items", "title": "rel" }
              ]
            }
            """;

        var html = OgcResponseFormatter.BuildHtmlDocument("Test", json);

        html.Should().NotContain("href=\"javascript:");
        html.Should().NotContain("href=\" data:");
        html.Should().NotContain("href=\"vbscript:");
        html.Should().NotContain("href=\"//evil.example");
        html.Should().Contain("href=\"https://example.test/ok?f=html\"");
        html.Should().Contain("href=\"/ogc/features/collections/a/items?f=html\"");
    }

    [UnitTest]
    public void BuildHtmlDocument_LinksThatAlreadyCarryAFormat_CarryOnlyHtml()
    {
        var json = """
            {
              "type": "FeatureCollection",
              "links": [
                { "href": "/ogc/features/collections/a/items?limit=10&offset=10&f=html", "rel": "next", "type": "text/html" },
                { "href": "/ogc/features/collections/a/items?f=geojson#top", "rel": "self", "type": "application/geo+json" },
                { "href": "/ogc/features/collections/a/items?f=json", "rel": "alternate", "type": "application/json" }
              ]
            }
            """;

        var html = OgcResponseFormatter.BuildHtmlDocument("Test", json);

        html.Should().Contain("href=\"/ogc/features/collections/a/items?limit=10&amp;offset=10&amp;f=html\"");
        html.Should().Contain("href=\"/ogc/features/collections/a/items?f=html#top\"");
        html.Should().Contain("href=\"/ogc/features/collections/a/items?f=json\"");
        html.Should().NotContain("f=html&amp;f=html");
    }

    [UnitTest]
    public async Task FormatMetadataResponse_JsonLinkWithFormat_ReplacesFormatWithHtml()
    {
        var payload = new LandingPage
        {
            Title = "Test",
            Links =
            [
                Link.Create("/ogc/records/collections?f=json", "data", MediaTypes.Json),
                Link.Create("/ogc/records?f=json", "alternate", MediaTypes.Json)
            ]
        };

        var html = await RenderMetadataHtmlAsync(payload);

        html.Should().Contain("href=\"/ogc/records/collections?f=html\"");
        html.Should().Contain("href=\"/ogc/records?f=json\"");
        html.Should().NotContain("f=json&amp;f=html");
    }

    [UnitTest]
    public async Task FormatMetadataResponse_UnsafeLinkSchemes_OmitsAnchorElements()
    {
        var payload = new LandingPage
        {
            Title = "Test",
            Links =
            [
                Link.Create("javascript:alert(1)", "about", "text/html"),
                Link.Create("\tjava\nscript:alert(1)", "about", "text/html"),
                Link.Create("data:text/html,hi", "about", "text/html"),
                Link.Create("http://example.test/safe", "self", "text/html"),
                Link.Create("/ogc/records", "items", "text/html")
            ]
        };

        var html = await RenderMetadataHtmlAsync(payload);

        html.Should().NotContain("href=\"javascript:");
        html.Should().NotContain("href=\"\tjava");
        html.Should().NotContain("href=\"data:");
        html.Should().Contain("href=\"http://example.test/safe\"");
        html.Should().Contain("href=\"/ogc/records\"");
    }

    [UnitTest]
    public void BuildGmlSingleFeature_MalformedPointCoordinates_EscapesXmlText()
    {
        var feature = new GeoJsonFeature
        {
            Id = 1,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "1 2</gml:pos><injected/>"
            }
        };

        var gml = OgcResponseFormatter.BuildGmlSingleFeature(feature);

        gml.Should().Contain("<app:Feature");
        gml.Should().NotContain("<wfs:FeatureCollection");
        gml.Should().NotContain("<injected/>");
        gml.Should().Contain("&lt;/gml:pos&gt;&lt;injected/&gt;");
    }

    private static async Task<string> RenderMetadataHtmlAsync(LandingPage payload)
    {
        var result = OgcCommonUtilities.FormatMetadataResponse(
            payload, OgcJsonContext.Default.LandingPage, MediaTypes.Html, "Landing");
        await using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
    }
}
