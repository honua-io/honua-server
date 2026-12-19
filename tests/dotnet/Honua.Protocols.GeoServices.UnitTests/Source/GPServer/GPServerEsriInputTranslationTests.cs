// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Protocols.GeoServices.GPServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

[Protocol(TestProtocols.GPServer)]
public sealed class GPServerEsriInputTranslationTests
{
    [UnitTest]
    public void Translate_NativeStringAndBase64Inputs_PassThroughUnchanged()
    {
        const string wkb = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] = wkb,
            ["srid"] = "4326",
            ["distance"] = "25.5"
        };

        var result = Translate(inputs);

        result.Translated.Should().BeFalse();
        result.CapabilityMessage.Should().BeNull();
        result.Inputs["wkb"].Should().Be(wkb);
        result.Inputs["srid"].Should().Be("4326");
        result.Inputs["distance"].Should().Be("25.5");
    }

    [UnitTest]
    public void Translate_GsrGeometryPoint_RewritesToBase64WkbAndDerivesSrid()
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] = """{"x":-118.15,"y":33.80,"spatialReference":{"wkid":4326}}""",
            ["distance"] = "10"
        };

        var result = GPServerEsriInputTranslation.Translate(inputs);

        result.Translated.Should().BeTrue();
        result.CapabilityMessage.Should().BeNull();
        result.InputSpatialReference.Should().Be(4326);
        // The derived srid is surfaced as the canonical 'srid' input.
        result.Inputs["srid"].Should().Be("4326");

        var geometry = DecodeWkb(result.Inputs["wkb"]);
        geometry.Should().BeOfType<Point>();
        var point = (Point)geometry;
        point.X.Should().BeApproximately(-118.15, 1e-9);
        point.Y.Should().BeApproximately(33.80, 1e-9);
    }

    [UnitTest]
    public void Translate_GsrPolygonRings_RewritesToPolygonWkb()
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["targetWkb"] =
                """{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]],"spatialReference":{"wkid":3857}}""",
            ["srid"] = "3857"
        };

        var result = GPServerEsriInputTranslation.Translate(inputs);

        result.Translated.Should().BeTrue();
        var geometry = DecodeWkb(result.Inputs["targetWkb"]);
        geometry.Should().BeAssignableTo<Polygon>();
        geometry.Area.Should().BeApproximately(100.0, 1e-6);
        // Existing explicit srid input is preserved (not overwritten).
        result.Inputs["srid"].Should().Be("3857");
    }

    [UnitTest]
    public void Translate_SingleFeatureFeatureSet_RewritesGeometryAndDerivesSrid()
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] =
                """
                {
                  "geometryType": "esriGeometryPoint",
                  "spatialReference": { "wkid": 4326 },
                  "features": [ { "geometry": { "x": 1.0, "y": 2.0 }, "attributes": { "id": 1 } } ]
                }
                """,
            ["distance"] = "5"
        };

        var result = GPServerEsriInputTranslation.Translate(inputs);

        result.Translated.Should().BeTrue();
        result.RequiresFeatureCollectionExecution.Should().BeFalse();
        result.InputSpatialReference.Should().Be(4326);

        var geometry = DecodeWkb(result.Inputs["wkb"]);
        geometry.Should().BeOfType<Point>();
        ((Point)geometry).X.Should().BeApproximately(1.0, 1e-9);
    }

    [UnitTest]
    public void Translate_MultiFeatureFeatureSet_SurfacesFeatureCollectionCapabilityMessage()
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] =
                """
                {
                  "geometryType": "esriGeometryPoint",
                  "spatialReference": { "wkid": 4326 },
                  "features": [
                    { "geometry": { "x": 1.0, "y": 2.0 } },
                    { "geometry": { "x": 3.0, "y": 4.0 } }
                  ]
                }
                """
        };

        var result = GPServerEsriInputTranslation.Translate(inputs);

        result.Translated.Should().BeFalse();
        result.RequiresFeatureCollectionExecution.Should().BeTrue();
        result.CapabilityMessage.Should().NotBeNull();
        result.CapabilityMessage.Should().Contain("feature-collection");
        result.CapabilityMessage.Should().Contain("2 features");
    }

    [UnitTest]
    public void Translate_FeatureSetMissingGeometry_SurfacesCapabilityMessage()
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] = """{ "features": [ { "attributes": { "id": 1 } } ] }"""
        };

        var result = Translate(inputs);

        result.Translated.Should().BeFalse();
        result.CapabilityMessage.Should().Contain("geometry");
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [InlineData("""{"features":[1]}""")]
    [InlineData("""{"features":["geometry"]}""")]
    [InlineData("""{"features":[[{"geometry":{"x":0,"y":0}}]]}""")]
    [InlineData("""{"features":[null]}""")]
    public void Translate_SingleNonObjectFeature_ReturnsCapabilityMessage(string featureSet)
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Input_Geometry"] = featureSet,
        };

        var result = Translate(inputs);

        result.CapabilityMessage.Should().Contain("Input_Geometry");
        result.Translated.Should().BeFalse();
    }

    private static GPServerEsriInputTranslation.GeoServicesInputTranslationResult Translate(IReadOnlyDictionary<string, string> inputs)
        => GPServerEsriInputTranslation.Translate(inputs);

    [UnitTest]
    public void Translate_GsrWebMercatorAlias_EmbedsTheNormalizedSridInTheEwkb()
    {
        // The executors read the SRID embedded in the EWKB, so the GSR 102100 alias must be
        // normalized there too, not only on the reported InputSpatialReference.
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wkb"] = """{"x":-13152560.0,"y":4002406.0,"spatialReference":{"wkid":102100,"latestWkid":3857}}"""
        };

        var result = GPServerEsriInputTranslation.Translate(inputs, featureCollectionParameters: null, includeDerivedSrid: false);

        result.CapabilityMessage.Should().BeNull();
        result.InputSpatialReference.Should().Be(3857);
        result.Inputs.Should().NotContainKey("srid", "the caller's process declares no srid parameter");
        var point = (Point)DecodeWkb(result.Inputs["wkb"]);
        point.SRID.Should().Be(3857);
        point.X.Should().Be(-13152560.0);
        point.Y.Should().Be(4002406.0);
    }

    private static Geometry DecodeWkb(string base64)
    {
        var reader = new WKBReader { HandleSRID = true };
        return reader.Read(Convert.FromBase64String(base64));
    }
}
