// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features.Services;

public sealed class OgcGmlImportRoundTripTests
{
    private const string PointGml = """<gml:Point srsName="http://www.opengis.net/def/crs/OGC/1.3/CRS84"><gml:pos>-157.8 21.3</gml:pos></gml:Point>""";

    private static readonly string[] RepeatedTags = ["civic", "historic"];

    [UnitTest]
    public async Task OgcFeaturesGml_ImportsBackWithEveryAttributeAndTheGeometry()
    {
        var gml = OgcResponseFormatter.BuildGmlFeatureCollection(
        [
            GmlFeature.Create(1, PointGml, ImmutableDictionary<string, object?>.Empty
                .Add("name", "alpha").Add("population", 350000).Add("active", false)),
            GmlFeature.Create(2, PointGml, ImmutableDictionary<string, object?>.Empty
                .Add("name", "bravo").Add("population", 12).Add("active", true)),
        ]);

        var features = await ReadAsync(gml);

        features.Should().HaveCount(2);
        features[0].Attributes["name"].Should().Be("alpha");
        features[0].Attributes["population"].Should().Be("350000");
        features[1].Attributes["active"].Should().Be("True");
        features[0].Attributes.GetNames().Should().NotContain("property");
        features[0].Geometry.Coordinate.X.Should().Be(-157.8);
        (await GmlFormatReader.TryDetectSridAsync(new MemoryStream(Encoding.UTF8.GetBytes(gml)), CancellationToken.None))
            .Should().Be(4326);
    }

    [UnitTest]
    public async Task OgcFeaturesGml_FieldNamesWithSpacesAndMarkup_ImportBackExactly()
    {
        var gml = OgcResponseFormatter.BuildGmlFeatureCollection(
        [
            GmlFeature.Create(1, PointGml, ImmutableDictionary<string, object?>.Empty
                .Add("site name", "Honolulu Hale").Add("site_name", "Iolani Palace").Add("a<b & \"c\"", "marked").Add("tab\there", "tabbed")),
        ]);

        var feature = (await ReadAsync(gml)).Should().ContainSingle().Subject;

        feature.Attributes["site name"].Should().Be("Honolulu Hale");
        feature.Attributes["site_name"].Should().Be("Iolani Palace");
        feature.Attributes["a<b & \"c\""].Should().Be("marked");
        feature.Attributes["tab\there"].Should().Be("tabbed");
    }

    [UnitTest]
    public async Task WfsGml32Members_ImportBackWithEncodedNamesNullsAndRepeatedValues()
    {
        const string gml = """
            <wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:app="https://example.test/app" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <wfs:member>
                <app:sites gml:id="sites.1">
                  <app:geometry><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>21.3 -157.8</gml:pos></gml:Point></app:geometry>
                  <app:site_x0020_name>Honolulu Hale</app:site_x0020_name>
                  <app:closed xsi:nil="true"/>
                  <app:tag>civic</app:tag>
                  <app:tag>historic</app:tag>
                </app:sites>
              </wfs:member>
            </wfs:FeatureCollection>
            """;

        var feature = (await ReadAsync(gml)).Should().ContainSingle().Subject;

        feature.Attributes["site name"].Should().Be("Honolulu Hale");
        feature.Attributes["closed"].Should().BeNull();
        feature.Attributes["tag"].Should().BeEquivalentTo(RepeatedTags);
        feature.Geometry.Coordinate.X.Should().Be(-157.8);
    }

    [UnitTest]
    public async Task OgcFeaturesGml_ArraysAndNulls_MatchGeoJsonAndRoundTrip()
    {
        using var tagsDoc = System.Text.Json.JsonDocument.Parse("""["civic","historic"]""");
        using var nullDoc = System.Text.Json.JsonDocument.Parse("null");
        var tagsElement = tagsDoc.RootElement.Clone();
        var nullElement = nullDoc.RootElement.Clone();

        var gml = OgcResponseFormatter.BuildGmlFeatureCollection(
        [
            GmlFeature.Create(1, PointGml, ImmutableDictionary<string, object?>.Empty
                .Add("name", "Honolulu Hale")
                .Add("tags", tagsElement)
                .Add("clr_tags", RepeatedTags)
                .Add("notes", null)
                .Add("json_null", nullElement)),
        ]);

        var geoJson = BuildGeoJsonArraysAndNullsMarkup(tagsElement, nullElement);

        AssertArraysAndNullsMarkup(gml);
        AssertArraysAndNullsMarkup(geoJson);

        var feature = (await ReadAsync(gml)).Should().ContainSingle().Subject;
        feature.Attributes["name"].Should().Be("Honolulu Hale");
        feature.Attributes["tags"].Should().BeEquivalentTo(RepeatedTags);
        feature.Attributes["clr_tags"].Should().BeEquivalentTo(RepeatedTags);
        feature.Attributes["notes"].Should().BeNull();
        feature.Attributes["json_null"].Should().BeNull();
    }

    private static string BuildGeoJsonArraysAndNullsMarkup(
        System.Text.Json.JsonElement tagsElement,
        System.Text.Json.JsonElement nullElement)
        => OgcResponseFormatter.BuildGmlFeatureCollection(
        [
            new Honua.Protocols.Ogc.Common.GeoJsonFeature
            {
                Id = 1,
                Properties = new Dictionary<string, object?>
                {
                    ["name"] = "Honolulu Hale",
                    ["tags"] = tagsElement,
                    ["clr_tags"] = RepeatedTags,
                    ["notes"] = null,
                    ["json_null"] = nullElement,
                },
            },
        ]);

    private static void AssertArraysAndNullsMarkup(string xml)
    {
        xml.Should().Contain("""<app:property name="notes" xsi:nil="true" />""");
        xml.Should().Contain("""<app:property name="json_null" xsi:nil="true" />""");
        xml.Should().Contain("""<app:property name="tags">civic</app:property>""");
        xml.Should().Contain("""<app:property name="tags">historic</app:property>""");
        xml.Should().Contain("""<app:property name="clr_tags">civic</app:property>""");
        xml.Should().Contain("""<app:property name="clr_tags">historic</app:property>""");
        xml.Should().NotContain("""["civic","historic"]""");
    }

    [UnitTest]
    public void OgcFeaturesGmlSingleFeature_WithNullAndArray_ProducesValidXml()
    {
        using var tagsDoc = System.Text.Json.JsonDocument.Parse("""["civic","historic"]""");
        var singleFeatureGml = OgcResponseFormatter.BuildGmlSingleFeature(
            GmlFeature.Create(1, PointGml, ImmutableDictionary<string, object?>.Empty
                .Add("tags", tagsDoc.RootElement.Clone())
                .Add("notes", null)));

        System.Xml.Linq.XDocument.Parse(singleFeatureGml).Root.Should().NotBeNull();
        singleFeatureGml.Should().Contain("""<app:property name="notes" xsi:nil="true" />""");
        singleFeatureGml.Should().Contain("""<app:property name="tags">civic</app:property>""");
        singleFeatureGml.Should().Contain("""<app:property name="tags">historic</app:property>""");
    }

    private static async Task<List<IFeature>> ReadAsync(string gml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gml));
        var features = new List<IFeature>();
        await foreach (var feature in GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        return features;
    }
}
