// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    [InlineData("2.0.0")]
    [Protocol(TestProtocols.Wfs10)]
    [Protocol(TestProtocols.Wfs11)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs10, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs11, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Operation(Operations.Query)]
    public async Task Wfs_GetFeature_ProjectedMembers_PreserveSchemaOrderAndValues(string version)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION={version}&TYPENAME=Test_Layer&MAXFEATURES=2" +
            "&PROPERTYNAME=category,name,category&SORTBY=objectid%20A");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var members = XDocument.Parse(content).Descendants(XName.Get("Test_Layer", WebAppFixture.TestWfsNamespaceUri)).ToArray();
        members.Should().HaveCount(2);
        foreach (var member in members)
        {
            member.Elements().Select(element => element.Name.LocalName).Should().Equal("name", "category");
        }

        members[0].Elements().Select(element => element.Value).Should().Equal("Test Feature", "test");
        members[1].Elements().Select(element => element.Value).Should().Equal("Another Feature", "sample");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Operation(Operations.Query)]
    public async Task Wfs_GetFeature_ProjectedCsv_AlignsRowsWithSchemaOrderedHeaders()
    {
        using var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=2" +
            "&PROPERTYNAME=category,name,category&SORTBY=objectid%20A&OUTPUTFORMAT=csv");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var lines = content.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(3);
        lines[0].Should().Be("typeName,id,name,category,geometry");
        lines[1].Should().Contain(",Test Feature,test,");
        lines[2].Should().Contain(",Another Feature,sample,");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_CsvWithDifferentProjections_LeavesMissingCellsEmpty()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="csv" count="100"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
              </wfs:Query>
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>category</wfs:PropertyName>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        using var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);

        var lines = responseBody.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("typeName,id,name,category,geometry");
        lines.Should().Contain(line => line.Contains(",Test Feature,,", StringComparison.Ordinal));
        lines.Should().Contain(line => line.Contains(",,test,", StringComparison.Ordinal));
    }

    [IntegrationTheory]
    [InlineData("1.0.0", "name", 0)]
    [InlineData("1.0.0", "name,geometry", 1)]
    [InlineData("1.0.0", "*", 1)]
    [InlineData("1.0.0", null, 1)]
    [InlineData("1.1.0", "name", 0)]
    [InlineData("1.1.0", "name,test:geometry", 1)]
    [InlineData("1.1.0", "*", 1)]
    [InlineData("1.1.0", null, 1)]
    [InlineData("2.0.0", "name", 0)]
    [InlineData("2.0.0", "name,test:geometry", 1)]
    [InlineData("2.0.0", "*", 1)]
    [InlineData("2.0.0", null, 1)]
    [Protocol(TestProtocols.Wfs10)]
    [Protocol(TestProtocols.Wfs11)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs10, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs11, "GetFeature")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_PropertyProjection_ControlsOptionalGeometry(
        string version, string? propertyName, int geometryCount)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION={version}&TYPENAME=Test_Layer&MAXFEATURES=1" +
            (propertyName is null ? string.Empty : $"&PROPERTYNAME={Uri.EscapeDataString(propertyName)}"));
        await AssertProjectedGeometryAsync(response, geometryCount);
    }

    [IntegrationTheory]
    [InlineData("name", 0)]
    [InlineData("name,test:shape", 1)]
    [InlineData("*", 1)]
    [InlineData(null, 1)]
    [Endpoint("POST /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_PostGetFeature_PropertyProjection_ControlsOptionalGeometry(
        string? propertyName, int geometryCount)
    {
        XNamespace wfs = "http://www.opengis.net/wfs/2.0";
        var query = new XElement(wfs + "Query", new XAttribute("typeNames", "test:Test_Layer"));
        if (propertyName is not null)
        {
            query.Add(propertyName.Split(',').Select(name => new XElement(wfs + "PropertyName", name)));
        }

        var request = new XElement(wfs + "GetFeature",
            new XAttribute("service", "WFS"), new XAttribute("version", "2.0.0"),
            new XAttribute("count", "1"), new XAttribute(XNamespace.Xmlns + "test", WebAppFixture.TestWfsNamespaceUri),
            query);
        using var requestContent = new StringContent(request.ToString(), Encoding.UTF8, "application/xml");
        using var response = await _fixture.Client.PostAsync("/wfs", requestContent);
        await AssertProjectedGeometryAsync(response, geometryCount);
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Operation(Operations.Query)]
    public async Task Wfs_GetFeature_CsvWithFieldAliasAndComputedField_UsesExposedHeadersAndEvaluatedValues()
    {
        var application = await StartIsolatedApplicationAsync();
        try
        {
            ConfigureCsvAliasAndComputedField(application);
            await AssertCsvUsesExposedFieldsAsync(application.Client);
        }
        finally
        {
            await application.DisposeAsync();
        }
    }

    internal static async Task AssertCsvUsesExposedFieldsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=2" +
            "&PROPERTYNAME=name,kind,category_upper&SORTBY=objectid%20A&OUTPUTFORMAT=csv");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(3);
        lines[0].Should().Be("typeName,id,name,kind,category_upper,geometry");
        lines[1].Should().Contain(",Test Feature,test,TEST,");
        lines[2].Should().Contain(",Another Feature,sample,SAMPLE,");
    }

    internal static void ConfigureCsvAliasAndComputedField(WebAppFixture application)
    {
        var snapshot = application.GetCurrentV2GraphSnapshot();
        var publication = snapshot.Graph.Publications.First(static p => p.LayerIndex == WebAppFixture.TestLayerId);
        var resource = snapshot.Graph.Resources.Single(r => r.Metadata.Id == publication.ResourceId);
        MetadataV2Field[] fields =
        [
            .. resource.SchemaFields,
            new MetadataV2Field
            {
                Name = "category_upper",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Expression = "Upper($feature.category)",
            },
        ];
        var aliases = new Dictionary<string, string> { ["category"] = "kind" };
        application.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources.Select(r => r.Metadata.Id == resource.Metadata.Id ? r with { SchemaFields = fields } : r)],
            Publications = [.. graph.Publications.Select(p => p.ResourceId == resource.Metadata.Id ? p with { FieldAliases = aliases } : p)],
        });
    }

    private static async Task AssertProjectedGeometryAsync(HttpResponseMessage response, int geometryCount)
    {
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var document = XDocument.Parse(content);
        document.Descendants(XName.Get("name", WebAppFixture.TestWfsNamespaceUri)).Should().ContainSingle();
        document.Descendants(XName.Get("shape", WebAppFixture.TestWfsNamespaceUri))
            .Should().HaveCount(geometryCount);
    }
}
