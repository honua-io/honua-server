// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols;

public sealed partial class PublicPublicationIdentityTests
{
    [IntegrationTheory]
    [InlineData("1.0.0", "Other", "Other")]
    [InlineData("1.0.0", "Points", "Points")]
    [InlineData("1.0.0", "authored:layer", "layer")]
    [InlineData("1.1.0", "Other", "Other")]
    [InlineData("1.1.0", "Points", "Points")]
    [InlineData("1.1.0", "authored:layer", "layer")]
    [InlineData("2.0.0", "Other", "Other")]
    [InlineData("2.0.0", "Points", "Points")]
    [InlineData("2.0.0", "authored:layer", "layer")]
    [Protocol(TestProtocols.Wfs10, TestProtocols.Wfs11, TestProtocols.Wfs20)]
    [Operation(Operations.GetMetadata)]
    [InterfaceOperation(TestProtocols.Wfs10, "DescribeFeatureType")]
    [InterfaceOperation(TestProtocols.Wfs11, "DescribeFeatureType")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    [Endpoint("GET /wfs")]
    public async Task DescribeFeatureType_AdvertisedNamespace_DefinesPublicationInThatNamespace(
        string version, string resourceName, string localName)
    {
        ConfigureSchemaPublication(resourceName);
        var capabilities = await ReadXmlAsync($"/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION={version}");
        var advertisedName = capabilities.Descendants().Single(name => name.Name.LocalName == "Name"
            && name.Parent!.Name.LocalName == "FeatureType"
            && name.Value.EndsWith($":{localName}", StringComparison.Ordinal));
        var prefix = advertisedName.Value.Split(':', 2)[0];
        var advertisedNamespace = advertisedName.GetNamespaceOfPrefix(prefix)!;
        advertisedNamespace.Should().NotBeNull("advertised feature types need a namespace declaration");
        var typeParameter = version == "2.0.0" ? "TYPENAMES" : "TYPENAME";
        var schema = await ReadXmlAsync($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION={version}&{typeParameter}={Uri.EscapeDataString(advertisedName.Value)}");

        schema.Root!.Attribute("targetNamespace")!.Value.Should().Be(advertisedNamespace.NamespaceName);
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        schema.Root.Elements(xsd + "element").Should().Contain(element => element.Attribute("name")!.Value == localName);
    }

    [IntegrationTheory]
    [InlineData("1.1.0")]
    [InlineData("2.0.0")]
    [Protocol(TestProtocols.Wfs11, TestProtocols.Wfs20)]
    [Operation(Operations.GetMetadata)]
    [InterfaceOperation(TestProtocols.Wfs11, "DescribeFeatureType")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    [Endpoint("GET /wfs")]
    public async Task DescribeFeatureType_MixedNamespaces_ImportsResolvablePublicationSchema(string version)
    {
        ConfigureDistinctStyleResources();
        ConfigureDistinctStorageLayers();
        ConfigureSchemaPublication("Other");
        var schema = await ReadXmlAsync($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION={version}");
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        const string dataNamespace = "http://www.opengis.net/cite/data";
        var import = schema.Root!.Elements(xsd + "import")
            .SingleOrDefault(element => element.Attribute("namespace")?.Value == dataNamespace);
        import.Should().NotBeNull();
        var location = new Uri(import!.Attribute("schemaLocation")!.Value);
        var imported = await ReadXmlAsync(location.PathAndQuery);

        imported.Root!.Attribute("targetNamespace")!.Value.Should().Be(dataNamespace);
        imported.Root.Elements(xsd + "element").Should().Contain(element => element.Attribute("name")!.Value == "Other");
    }

    private void ConfigureDistinctStorageLayers()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var secondary = graph.Publications.Single(publication => publication.Metadata.Id == SecondPublicationId);
        SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            StorageBindings = graph.StorageBindings.Select(binding => binding.Metadata.Id == secondary.StorageBindingId
                ? binding with { StorageLayerId = 42 } : binding).ToArray(),
        });
    }

    private void ConfigureSchemaPublication(string resourceName)
    {
        var primaryResourceId = SeparatePrimaryResource();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == primaryResourceId
                ? resource with { Metadata = resource.Metadata with { Name = resourceName }, Extensions = DeclaredWfsExtensions(resourceName) ?? resource.Extensions }
                : resource).ToArray(),
        });
    }

    // Both services name the type after the resource, so a resource renamed for one service
    // must not be shared with the other or both would answer to the new name.
    private string SeparatePrimaryResource()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var primaryResourceId = graph.Publications.Single(publication => publication.Metadata.Id == PublicationId).ResourceId;
        if (graph.Publications.Count(publication => publication.ResourceId == primaryResourceId) > 1)
        {
            ConfigureDistinctStyleResources();
            ConfigureDistinctStorageLayers();
        }

        return primaryResourceId;
    }

    // "Other" and "Points" stand for resources that follow an external application schema: they
    // declare its namespace and its WFS 1.0 schema document under extensions.wfs.
    private static Dictionary<string, JsonElement>? DeclaredWfsExtensions(string resourceName)
    {
        var (prefix, uri) = resourceName switch
        {
            "Other" => ("cdf", "http://www.opengis.net/cite/data"),
            "Points" => ("cgf", "http://www.opengis.net/cite/geometry"),
            _ => (null, null)
        };
        if (prefix is null)
        {
            return null;
        }

        var declared = new JsonObject
        {
            ["namespace"] = new JsonObject { ["prefix"] = prefix, ["uri"] = uri },
            ["legacyEncoding"] = new JsonObject
            {
                ["wfs10Schema"] = $"""<xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" targetNamespace="{uri}"><xsd:element name="{resourceName}"/></xsd:schema>"""
            }
        };
        return new Dictionary<string, JsonElement> { ["wfs"] = JsonSerializer.SerializeToElement(declared) };
    }
}
