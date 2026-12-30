// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MultiQueryXmlWithTwoTypesInFirstQuery_NextLinkAlignsFiltersAndSucceeds()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string firstMarker = "MultiTypePagingFirst";
        const string secondMarker = "MultiTypePagingSecond";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, firstMarker);
        await fixture.InsertFeatureAsync(1, firstMarker);
        await fixture.InsertFeatureAsync(2, secondMarker);

        var requestBody = BuildMultiTypePagingXml(firstMarker, secondMarker);
        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        using var response = await fixture.Client.PostAsync("/wfs", requestContent);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var nextHref = XDocument.Parse(content).Root?.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "next", StringComparison.OrdinalIgnoreCase))?.Value
            ?? throw new InvalidOperationException(content);

        using var nextResponse = await fixture.Client.GetAsync(new Uri(nextHref).PathAndQuery);
        var nextContent = await nextResponse.Content.ReadAsStringAsync();
        nextResponse.StatusCode.Should().Be(HttpStatusCode.OK, nextContent);

        XNamespace featureNamespace = WebAppFixture.TestWfsNamespaceUri;
        var names = XDocument.Parse(nextContent).Descendants(featureNamespace + "name").Select(element => element.Value).ToArray();
        names.Should().Contain(secondMarker).And.NotContain(firstMarker);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_MultiQueryXml_DoesNotLeakQuery1SortOrSrsNameToQuery2()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        RemoveCategoryFromLayer1(fixture);
        await InsertPointFeatureAsync(fixture, WebAppFixture.TestLayerId, """{"name":"MultiQuerySortA","category":"alpha"}""");
        await InsertPointFeatureAsync(fixture, 1, """{"name":"MultiQuerySortB"}""");

        using var requestContent = new StringContent(BuildMultiQuerySortAndSrsXml(), Encoding.UTF8, "application/xml");
        using var response = await fixture.Client.PostAsync("/wfs", requestContent);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        XNamespace featureNamespace = WebAppFixture.TestWfsNamespaceUri;
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        var doc = XDocument.Parse(content);
        var secondMember = doc.Descendants(featureNamespace + "Related_Test_Layer_1").Should().ContainSingle().Which;
        var pointSrs = secondMember.Descendants(gml + "Point").Should().ContainSingle().Which.Attribute("srsName");
        pointSrs.Should().NotBeNull();
        pointSrs!.Value.Should().Contain("4326").And.NotContain("3857");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_MultiQueryXml_PagingNextLinkPreservesPerQuerySortAndSrsName()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        RemoveCategoryFromLayer1(fixture);
        await InsertPointFeatureAsync(fixture, WebAppFixture.TestLayerId, """{"name":"PageSortAlpha","category":"aaa"}""");
        await InsertPointFeatureAsync(fixture, WebAppFixture.TestLayerId, """{"name":"PageSortZeta","category":"zzz"}""");
        await InsertPointFeatureAsync(fixture, 1, """{"name":"PageSortGamma"}""");

        using var requestContent = new StringContent(BuildMultiQueryPagedSortAndSrsXml(), Encoding.UTF8, "application/xml");
        using var page1Response = await fixture.Client.PostAsync("/wfs", requestContent);
        var page1Doc = await ReadXmlOkAsync(page1Response);
        AssertSingleFeature(page1Doc, "Test_Layer", ("PageSortZeta", "3857"));

        using var page2Response = await fixture.Client.GetAsync(ReadNextPathAndQuery(page1Doc));
        var page2Doc = await ReadXmlOkAsync(page2Response);
        AssertSingleFeature(page2Doc, "Test_Layer", ("PageSortAlpha", "3857"));

        using var page3Response = await fixture.Client.GetAsync(ReadNextPathAndQuery(page2Doc));
        var page3Doc = await ReadXmlOkAsync(page3Response);
        AssertSingleFeature(page3Doc, "Related_Test_Layer_1", ("PageSortGamma", "4326"));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MultiQueryXmlWithRepeatedTypeName_NextLinkDeduplicatesAndKeepsMatchTotal()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string firstMarker = "RepeatedTypeFirst";
        const string secondMarker = "RepeatedTypeSecond";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"{firstMarker}-1");
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"{firstMarker}-2");
        await fixture.InsertFeatureAsync(1, secondMarker);

        using var requestContent = new StringContent(
            BuildRepeatedTypePagingXml(firstMarker, secondMarker),
            Encoding.UTF8,
            "application/xml");
        using var page1Response = await fixture.Client.PostAsync("/wfs", requestContent);
        var page1Doc = await ReadXmlOkAsync(page1Response);
        ReadNumberMatched(page1Doc).Should().Be("3");
        var page1Next = ReadNextPathAndQuery(page1Doc);
        ReadTypeNameTokens(page1Next).Should().HaveCount(2);
        var page1Names = ReadFeatureNames(page1Doc);
        page1Names.Should().HaveCount(1);

        using var page2Response = await fixture.Client.GetAsync(page1Next);
        var page2Doc = await ReadXmlOkAsync(page2Response);
        ReadNumberMatched(page2Doc).Should().Be("3");
        var page2Names = ReadFeatureNames(page2Doc);
        page2Names.Should().HaveCount(1);

        using var page3Response = await fixture.Client.GetAsync(ReadNextPathAndQuery(page2Doc));
        var page3Doc = await ReadXmlOkAsync(page3Response);
        ReadNumberMatched(page3Doc).Should().Be("3");
        ReadNextAttribute(page3Doc).Should().BeNull();
        page1Names.Concat(page2Names).Concat(ReadFeatureNames(page3Doc))
            .Should().BeEquivalentTo([$"{firstMarker}-1", $"{firstMarker}-2", secondMarker]);
    }

    private static async Task<XDocument> ReadXmlOkAsync(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return XDocument.Parse(content);
    }

    private static XAttribute? ReadNextAttribute(XDocument doc) =>
        doc.Root?.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "next", StringComparison.OrdinalIgnoreCase));

    private static string ReadNextPathAndQuery(XDocument doc)
    {
        var nextAttr = ReadNextAttribute(doc);
        nextAttr.Should().NotBeNull();
        return new Uri(nextAttr!.Value).PathAndQuery;
    }

    private static string ReadNumberMatched(XDocument doc)
    {
        var attr = doc.Root?.Attribute("numberMatched");
        attr.Should().NotBeNull();
        return attr!.Value;
    }

    private static string[] ReadFeatureNames(XDocument doc)
    {
        XNamespace featureNamespace = WebAppFixture.TestWfsNamespaceUri;
        return doc.Descendants(featureNamespace + "name").Select(element => element.Value).ToArray();
    }

    private static string[] ReadTypeNameTokens(string nextPathAndQuery)
    {
        var rawQuery = new Uri($"http://localhost{nextPathAndQuery}").Query.TrimStart('?');
        var typeNamesParam = rawQuery
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => part.StartsWith("TYPENAMES=", StringComparison.OrdinalIgnoreCase));
        typeNamesParam.Should().NotBeNull(nextPathAndQuery);
        var value = Uri.UnescapeDataString(typeNamesParam!["TYPENAMES=".Length..]);
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string BuildRepeatedTypePagingXml(string firstMarker, string secondMarker) => $$"""
        <wfs:GetFeature service="WFS" version="2.0.0" count="1"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:Query typeNames="Test_Layer,Test_Layer,Test_Layer">
            <fes:Filter><fes:Or>
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{firstMarker}}-1</fes:Literal>
              </fes:PropertyIsEqualTo>
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{firstMarker}}-2</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Or></fes:Filter>
          </wfs:Query>
          <wfs:Query typeNames="Related_Test_Layer_1">
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{secondMarker}}</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
          </wfs:Query>
        </wfs:GetFeature>
        """;

    private static void AssertSingleFeature(
        XDocument doc,
        string localTypeName,
        (string Name, string Srid) expected)
    {
        XNamespace featureNamespace = WebAppFixture.TestWfsNamespaceUri;
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        var member = doc.Descendants(featureNamespace + localTypeName).Should().ContainSingle().Which;
        var nameElement = member.Element(featureNamespace + "name");
        nameElement.Should().NotBeNull();
        nameElement!.Value.Should().Be(expected.Name);
        var srsAttr = member.Descendants(gml + "Point").Should().ContainSingle().Which.Attribute("srsName");
        srsAttr.Should().NotBeNull();
        srsAttr!.Value.Should().Contain(expected.Srid);
    }

    private static string BuildMultiQueryPagedSortAndSrsXml() => """
        <wfs:GetFeature service="WFS" version="2.0.0" count="1"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:Query typeNames="Test_Layer" srsName="urn:ogc:def:crs:EPSG::3857">
            <fes:Filter><fes:Or>
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference><fes:Literal>PageSortAlpha</fes:Literal>
              </fes:PropertyIsEqualTo>
              <fes:PropertyIsEqualTo>
                <fes:ValueReference>name</fes:ValueReference><fes:Literal>PageSortZeta</fes:Literal>
              </fes:PropertyIsEqualTo>
            </fes:Or></fes:Filter>
            <fes:SortBy>
              <fes:SortProperty>
                <fes:ValueReference>category</fes:ValueReference>
                <fes:SortOrder>DESC</fes:SortOrder>
              </fes:SortProperty>
            </fes:SortBy>
          </wfs:Query>
          <wfs:Query typeNames="Related_Test_Layer_1">
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>PageSortGamma</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
          </wfs:Query>
        </wfs:GetFeature>
        """;

    private static string BuildMultiTypePagingXml(string firstMarker, string secondMarker) => $$"""
        <wfs:GetFeature service="WFS" version="2.0.0" count="2"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:Query typeNames="Test_Layer,Related_Test_Layer_1">
            <wfs:PropertyName>name</wfs:PropertyName>
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{firstMarker}}</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
          </wfs:Query>
          <wfs:Query typeNames="Secondary_Related_Layer">
            <wfs:PropertyName>name</wfs:PropertyName>
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{secondMarker}}</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
          </wfs:Query>
        </wfs:GetFeature>
        """;

    private static string BuildMultiQuerySortAndSrsXml() => """
        <wfs:GetFeature service="WFS" version="2.0.0" count="10"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:Query typeNames="Test_Layer" srsName="urn:ogc:def:crs:EPSG::3857">
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>MultiQuerySortA</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
            <fes:SortBy>
              <fes:SortProperty><fes:ValueReference>category</fes:ValueReference></fes:SortProperty>
            </fes:SortBy>
          </wfs:Query>
          <wfs:Query typeNames="Related_Test_Layer_1">
            <fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>name</fes:ValueReference><fes:Literal>MultiQuerySortB</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter>
          </wfs:Query>
        </wfs:GetFeature>
        """;

    private static void RemoveCategoryFromLayer1(WebAppFixture fixture)
    {
        fixture.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources.Select(resource =>
                resource.Metadata.Id == "res-layer-1"
                    ? resource with { SchemaFields = [.. resource.SchemaFields.Where(field => !field.Name.Equals("category", StringComparison.OrdinalIgnoreCase))] }
                    : resource)],
        });
    }

    private static async Task InsertPointFeatureAsync(WebAppFixture fixture, int layerId, string attributesJson)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.4, 37.8), 4326), @attrs::jsonb);
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("attrs", attributesJson);
        await command.ExecuteNonQueryAsync();
    }
}
