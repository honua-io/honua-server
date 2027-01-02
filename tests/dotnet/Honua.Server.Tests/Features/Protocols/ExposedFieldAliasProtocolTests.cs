// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols;

// A publication renames the geometry field geom_4326 to shape and population to residents, and declares a
// computed field. WFS and OGC API Features expose only the published names, accept them in queries, and
// evaluate the computed field; FeatureServer keeps the physical field names and their own aliases.
[Collection("Database")]
[Operation(Operations.Query)]
public sealed class ExposedFieldAliasProtocolTests : IAsyncLifetime
{
    private const string PhysicalGeometryName = "geom_4326";
    private const string ExposedGeometryName = "shape";
    private const string CustomExposedGeometryName = "footprint";
    private const string PhysicalPopulationName = "population";
    private const string ExposedPopulationName = "residents";
    private const string ComputedFieldName = "population_thousands";
    private const string PopulationFieldAlias = "Population";
    private const string TypeName = WebAppFixture.TestOgcLayerName;
    private const string CollectionId = "0";
    private const string FesFilterStart =
        "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\">";
    private static readonly (string Name, int Population, double Coordinate)[] SeededFeatures =
    [
        ("Alpha", 1000, 10d),
        ("Beta", 2500, 20d),
        ("Gamma", 4000, 30d),
    ];

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await SeedFeaturesAsync();
        PublishAliasesAndComputedField();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    [Endpoint("GET /wfs")]
    public async Task DescribeFeatureType_PublicationAliasesAndComputedField_DeclaresExposedNames()
    {
        var schema = await ReadXmlAsync($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={TypeName}");

        var declared = schema.Descendants().Where(static e => e.Name.LocalName == "element")
            .Select(static e => (string?)e.Attribute("name")).ToArray();
        declared.Should().Contain([ExposedGeometryName, ExposedPopulationName, ComputedFieldName]);
        declared.Should().NotContain([PhysicalGeometryName, PhysicalPopulationName]);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeatureGml_AliasedPropertyNamesInProjectionSortAndFilter_ReturnsExposedMembers()
    {
        var filter = Fes($"<fes:PropertyIsGreaterThan><fes:ValueReference>{ExposedPopulationName}</fes:ValueReference><fes:Literal>2000</fes:Literal></fes:PropertyIsGreaterThan>");
        var gml = await ReadXmlAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&PROPERTYNAME={ExposedPopulationName},{ComputedFieldName},{ExposedGeometryName}" +
            $"&SORTBY={ExposedPopulationName}%20DESC&FILTER={Uri.EscapeDataString(filter)}");

        var members = gml.Descendants().Where(static e => e.Name.LocalName == "member")
            .Select(static member => member.Elements().Single()).ToArray();
        members.Select(member => ChildValue(member, ExposedPopulationName)).Should().Equal("4000", "2500");
        members.Select(member => double.Parse(ChildValue(member, ComputedFieldName)!, CultureInfo.InvariantCulture))
            .Should().Equal(4d, 2.5d);
        members.Should().OnlyContain(member => member.Elements().Any(child => child.Name.LocalName == ExposedGeometryName));
        gml.Descendants().Select(static e => e.Name.LocalName).Should().NotContain([PhysicalGeometryName, PhysicalPopulationName]);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeatureGeoJson_PublicationAliasesAndComputedField_ReturnsExposedProperties()
    {
        using var document = await ReadJsonAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&OUTPUTFORMAT={Uri.EscapeDataString("application/geo+json")}&SORTBY={ExposedPopulationName}");

        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().HaveCount(SeededFeatures.Length);
        foreach (var (feature, seeded) in features.Zip(SeededFeatures))
        {
            var properties = feature.GetProperty("properties");
            properties.GetProperty(ExposedPopulationName).GetInt32().Should().Be(seeded.Population);
            properties.GetProperty(ComputedFieldName).GetDouble().Should().Be(seeded.Population / 1000d);
            properties.TryGetProperty(PhysicalPopulationName, out _).Should().BeFalse();
            properties.TryGetProperty(PhysicalGeometryName, out _).Should().BeFalse();
            feature.GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeatureGeoJson_SpatialFilterOnAliasedGeometry_ReturnsMatchingFeature()
    {
        var filter = Fes(
            $"<fes:BBOX><fes:ValueReference>{ExposedGeometryName}</fes:ValueReference>" +
            "<gml:Envelope srsName=\"urn:ogc:def:crs:EPSG::4326\"><gml:lowerCorner>15 15</gml:lowerCorner>" +
            "<gml:upperCorner>25 25</gml:upperCorner></gml:Envelope></fes:BBOX>");
        using var document = await ReadJsonAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&OUTPUTFORMAT={Uri.EscapeDataString("application/geo+json")}" +
            $"&PROPERTYNAME=name,{ComputedFieldName}&FILTER={Uri.EscapeDataString(filter)}");

        var feature = document.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        var properties = feature.GetProperty("properties");
        properties.GetProperty("name").GetString().Should().Be("Beta");
        properties.GetProperty(ComputedFieldName).GetDouble().Should().Be(2.5d);
        properties.TryGetProperty(ExposedPopulationName, out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeatureCsv_PublicationAliasesAndComputedField_ReturnsExposedHeadersAndEvaluatedValues()
    {
        var fullLines = await ReadCsvLinesAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&OUTPUTFORMAT=csv&SORTBY={ExposedPopulationName}");
        var fullHeaders = fullLines[0].Split(',');
        fullHeaders.Should().Contain([ExposedPopulationName, ComputedFieldName]);
        fullHeaders.Should().NotContain([PhysicalPopulationName, PhysicalGeometryName]);

        var residentsIndex = Array.IndexOf(fullHeaders, ExposedPopulationName);
        var computedIndex = Array.IndexOf(fullHeaders, ComputedFieldName);
        var fullRows = fullLines.Skip(1).Select(static line => line.Split(',')).ToArray();
        fullRows.Select(row => row[residentsIndex]).Should().Equal("1000", "2500", "4000");
        fullRows.Select(row => double.Parse(row[computedIndex], CultureInfo.InvariantCulture))
            .Should().Equal(1d, 2.5d, 4d);

        var projectedLines = await ReadCsvLinesAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&OUTPUTFORMAT=csv&PROPERTYNAME=name,{ExposedPopulationName},{ComputedFieldName}&SORTBY={ExposedPopulationName}");
        projectedLines[0].Should().Be($"typeName,id,name,{ExposedPopulationName},{ComputedFieldName},geometry");
        var projectedRows = projectedLines.Skip(1).Select(static line => line.Split(',')).ToArray();
        projectedRows.Select(row => row[3]).Should().Equal("1000", "2500", "4000");
        projectedRows.Select(row => double.Parse(row[4], CultureInfo.InvariantCulture))
            .Should().Equal(1d, 2.5d, 4d);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_AliasedNamesInValueReferenceSortAndFilter_ReturnsStoredValues()
    {
        var filter = Fes(
            $"<fes:PropertyIsGreaterThan><fes:ValueReference>{ExposedPopulationName}</fes:ValueReference>" +
            "<fes:Literal>2000</fes:Literal></fes:PropertyIsGreaterThan>");
        var query = $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&VALUEREFERENCE={ExposedPopulationName}&SORTBY={Uri.EscapeDataString($"{ExposedPopulationName} DESC")}" +
            $"&FILTER={Uri.EscapeDataString(filter)}";

        var values = await ReadXmlAsync(query);
        using var json = await ReadJsonAsync($"{query}&OUTPUTFORMAT={Uri.EscapeDataString("application/geo+json")}");

        values.Root!.Elements().Select(static member => member.Value).Should().Equal("4000", "2500");
        json.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties").GetProperty(ExposedPopulationName).GetInt32())
            .Should().Equal(4000, 2500);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_ComputedField_ReturnsTheEvaluatedValue()
    {
        var values = await ReadXmlAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={TypeName}" +
            $"&VALUEREFERENCE={ComputedFieldName}&SORTBY={ExposedPopulationName}");

        values.Root!.Elements().Select(static member => double.Parse(member.Value, CultureInfo.InvariantCulture))
            .Should().Equal(1d, 2.5d, 4d);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_AliasedNamesInPropertiesSortbyAndFilter_ReturnsExposedProperties()
    {
        using var document = await ReadJsonAsync(
            $"/ogc/features/collections/{CollectionId}/items?properties={ExposedPopulationName},{ComputedFieldName}" +
            $"&sortby=-{ExposedPopulationName}&filter-lang=cql2-text&filter={Uri.EscapeDataString($"{ExposedPopulationName} > 2000")}");

        var properties = document.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties")).ToArray();
        properties.Select(p => p.GetProperty(ExposedPopulationName).GetInt32()).Should().Equal(4000, 2500);
        properties.Select(p => p.GetProperty(ComputedFieldName).GetDouble()).Should().Equal(4d, 2.5d);
        properties.Should().OnlyContain(p => p.EnumerateObject().All(member =>
            member.Name == ExposedPopulationName || member.Name == ComputedFieldName));
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_SpatialFilterOnAliasedGeometry_ReturnsMatchingFeature()
    {
        using var document = await ReadJsonAsync(
            $"/ogc/features/collections/{CollectionId}/items?filter-lang=cql2-text" +
            $"&filter={Uri.EscapeDataString($"S_INTERSECTS({ExposedGeometryName}, BBOX(15, 15, 25, 25))")}");

        var feature = document.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        feature.GetProperty("properties").GetProperty("name").GetString().Should().Be("Beta");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.OgcApiFeatures)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/queryables")]
    public async Task GetQueryables_PublicationAliasesAndComputedField_ListsExposedNames()
    {
        using var document = await ReadJsonAsync($"/ogc/features/collections/{CollectionId}/queryables");

        var names = document.RootElement.GetProperty("properties").EnumerateObject().Select(static p => p.Name).ToArray();
        names.Should().Contain([ExposedGeometryName, ExposedPopulationName]);
        names.Should().NotContain([PhysicalGeometryName, PhysicalPopulationName]);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task GetFeatureServerLayer_PublicationAliasesPresent_KeepsPhysicalNamesAndFieldAlias()
    {
        using var document = await ReadJsonAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json");

        var population = document.RootElement.GetProperty("fields").EnumerateArray()
            .Single(static field => field.GetProperty("name").GetString() == PhysicalPopulationName);
        population.GetProperty("alias").GetString().Should().Be(PopulationFieldAlias);
        document.RootElement.GetProperty("fields").EnumerateArray()
            .Select(static field => field.GetProperty("name").GetString())
            .Should().NotContain(ExposedPopulationName);
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Create, Operations.Update)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /wfs")]
    public async Task Transaction_InsertUpdateAndReplaceWithAliasedProperties_PersistsToPhysicalColumns()
    {
        PublishCustomGeometryAlias();
        var insertBody = await PostWfsTransactionAsync(BuildAliasedInsertXml(("Delta", 5500), (41, 11)));
        insertBody.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        var (resourceId, objectId) = ExtractInsertedFeatureId(insertBody);
        await AssertPhysicalFeatureAsync(objectId, ("Delta", 5500), (11d, 41d));

        var updateBody = await PostWfsTransactionAsync(BuildAliasedUpdateXml((5500, 6200), (42, 12)));
        updateBody.Should().Contain("<wfs:totalUpdated>1</wfs:totalUpdated>");
        await AssertPhysicalFeatureAsync(objectId, ("Delta", 6200), (12d, 42d));

        var replaceBody = await PostWfsTransactionAsync(BuildAliasedReplaceXml(resourceId, ("Delta Replaced", 7300), (43, 13)));
        replaceBody.Should().Contain("<wfs:totalReplaced>1</wfs:totalReplaced>");
        await AssertPhysicalFeatureAsync(objectId, ("Delta Replaced", 7300), (13d, 43d));
    }

    private void PublishCustomGeometryAlias()
    {
        var aliases = new Dictionary<string, string>
        {
            [PhysicalGeometryName] = CustomExposedGeometryName,
            [PhysicalPopulationName] = ExposedPopulationName,
        };
        _fixture.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(p =>
                p.LayerIndex == WebAppFixture.TestLayerId ? p with { FieldAliases = aliases } : p)],
        });
    }

    private static string BuildAliasedInsertXml((string Name, int Residents) values, (int Lat, int Lon) point) =>
        $"""<wfs:Transaction service="WFS" version="2.0.0" xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:test="{WebAppFixture.TestWfsNamespaceUri}">""" +
        $"""<wfs:Insert><test:{WebAppFixture.TestOgcLayerLocalName}><test:name>{values.Name}</test:name><test:{ExposedPopulationName}>{values.Residents}</test:{ExposedPopulationName}>""" +
        $"""<test:{CustomExposedGeometryName}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>{point.Lat} {point.Lon}</gml:pos></gml:Point></test:{CustomExposedGeometryName}>""" +
        $"""</test:{WebAppFixture.TestOgcLayerLocalName}></wfs:Insert></wfs:Transaction>""";

    private static string BuildAliasedUpdateXml((int Match, int Updated) residents, (int Lat, int Lon) point) =>
        $"""<wfs:Transaction service="WFS" version="2.0.0" xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">""" +
        $"""<wfs:Update typeName="{WebAppFixture.TestOgcLayerLocalName}">""" +
        $"""<wfs:Property><wfs:ValueReference>{ExposedPopulationName}</wfs:ValueReference><wfs:Value>{residents.Updated}</wfs:Value></wfs:Property>""" +
        $"""<wfs:Property><wfs:ValueReference>{CustomExposedGeometryName}</wfs:ValueReference><wfs:Value><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>{point.Lat} {point.Lon}</gml:pos></gml:Point></wfs:Value></wfs:Property>""" +
        $"""<fes:Filter><fes:PropertyIsEqualTo><fes:ValueReference>{ExposedPopulationName}</fes:ValueReference><fes:Literal>{residents.Match}</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>""" +
        "</wfs:Update></wfs:Transaction>";

    private static string BuildAliasedReplaceXml(string resourceId, (string Name, int Residents) values, (int Lat, int Lon) point) =>
        $"""<wfs:Transaction service="WFS" version="2.0.0" xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:test="{WebAppFixture.TestWfsNamespaceUri}">""" +
        $"""<wfs:Replace><test:{WebAppFixture.TestOgcLayerLocalName} gml:id="{resourceId}"><test:name>{values.Name}</test:name><test:{ExposedPopulationName}>{values.Residents}</test:{ExposedPopulationName}>""" +
        $"""<test:{CustomExposedGeometryName}><gml:Point srsName="urn:ogc:def:crs:EPSG::4326"><gml:pos>{point.Lat} {point.Lon}</gml:pos></gml:Point></test:{CustomExposedGeometryName}>""" +
        $"""</test:{WebAppFixture.TestOgcLayerLocalName}><fes:Filter><fes:ResourceId rid="{resourceId}" /></fes:Filter></wfs:Replace></wfs:Transaction>""";

    private async Task<string> PostWfsTransactionAsync(string xml)
    {
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var response = await _fixture.Client.PostAsync("/wfs", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static (string ResourceId, long ObjectId) ExtractInsertedFeatureId(string responseXml)
    {
        var match = Regex.Match(
            responseXml,
            $"rid=\"(?<rid>{Regex.Escape(WebAppFixture.TestServiceId + "." + WebAppFixture.TestOgcLayerLocalName)}\\.(?<id>\\d+))\"",
            RegexOptions.CultureInvariant);
        match.Success.Should().BeTrue(responseXml);
        return (match.Groups["rid"].Value, long.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture));
    }

    private async Task AssertPhysicalFeatureAsync(long objectId, (string Name, int Population) expected, (double X, double Y) point)
    {
        using var document = await ReadJsonAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query" +
            $"?objectIds={objectId}&outFields=name,{PhysicalPopulationName}&f=json");
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be(expected.Name);
        feature.GetProperty("attributes").GetProperty(PhysicalPopulationName).GetInt32().Should().Be(expected.Population);
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().BeApproximately(point.X, 1e-6);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().BeApproximately(point.Y, 1e-6);
    }

    private static string Fes(string predicate) => $"{FesFilterStart}{predicate}</fes:Filter>";

    private static string? ChildValue(XElement member, string localName)
        => member.Elements().FirstOrDefault(child => child.Name.LocalName == localName)?.Value;

    private async Task SeedFeaturesAsync()
    {
        var rows = string.Join(
            ",",
            SeededFeatures.Select(static seeded => string.Create(
                CultureInfo.InvariantCulture,
                $"({WebAppFixture.TestLayerId}, ST_SetSRID(ST_MakePoint({seeded.Coordinate}, {seeded.Coordinate}), 4326), jsonb_build_object('name', '{seeded.Name}', '{PhysicalPopulationName}', {seeded.Population}))")));
        await _fixture.Postgres.ExecuteAsync(
            $"""
             DELETE FROM features WHERE layer_id = {WebAppFixture.TestLayerId};
             INSERT INTO features (layer_id, geometry, attributes) VALUES {rows};
             """,
            _fixture.CurrentSchema);
    }

    private void PublishAliasesAndComputedField()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var publication = snapshot.Graph.Publications.First(static p => p.LayerIndex == WebAppFixture.TestLayerId);
        var resource = snapshot.Graph.Resources.Single(r => r.Metadata.Id == publication.ResourceId);
        MetadataV2Field[] fields =
        [
            .. resource.SchemaFields.Select(static field => field.Name switch
            {
                ExposedGeometryName => field with { Name = PhysicalGeometryName },
                PhysicalPopulationName => field with { Alias = PopulationFieldAlias },
                _ => field,
            }),
            new MetadataV2Field
            {
                Name = ComputedFieldName,
                Type = MetadataV2FieldType.Double,
                Nullable = true,
                Expression = $"$feature.{PhysicalPopulationName} / 1000",
            },
        ];
        var aliases = new Dictionary<string, string>
        {
            [PhysicalGeometryName] = ExposedGeometryName,
            [PhysicalPopulationName] = ExposedPopulationName,
        };
        _fixture.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources.Select(r => r.Metadata.Id == resource.Metadata.Id ? Renamed(r, fields) : r)],
            Publications = [.. graph.Publications.Select(p => p.ResourceId == resource.Metadata.Id ? p with { FieldAliases = aliases } : p)],
        });
    }

    private static MetadataV2Object Renamed(MetadataV2Object resource, MetadataV2Field[] fields) => resource with
    {
        SchemaFields = fields,
        Spatial = resource.Spatial! with { PrimaryGeometryField = PhysicalGeometryName },
    };

    private async Task<XDocument> ReadXmlAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return XDocument.Parse(body);
    }

    private async Task<JsonDocument> ReadJsonAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private async Task<string[]> ReadCsvLinesAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    }
}
