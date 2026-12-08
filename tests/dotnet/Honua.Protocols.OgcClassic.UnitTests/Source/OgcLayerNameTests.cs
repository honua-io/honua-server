// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic;

public sealed class OgcLayerNameTests
{
    [UnitTest]
    public void ForPublications_PublishedServiceAndLayer_JoinsServiceAndLayerNames()
    {
        var name = NameOf(Service("r11h_svc"), Dataset("r11h_polys"));

        name.Qualified.Should().Be("r11h_svc:r11h_polys");
        name.ServicePart.Should().Be("r11h_svc");
        name.LayerPart.Should().Be("r11h_polys");
    }

    [UnitTest]
    public void ForPublications_ServiceWithPublicName_UsesPublicName()
    {
        var service = Service("internal-name") with { PublicName = "roads" };

        NameOf(service, Dataset("centerlines")).Qualified.Should().Be("roads:centerlines");
    }

    [UnitTest]
    public void ForPublications_NamesWithSpacesAndLeadingDigit_ReplaceCharactersXmlNamesCannotHold()
    {
        NameOf(Service("2024 Roads"), Dataset("Street Centerlines")).Qualified
            .Should().Be("_2024_Roads:Street_Centerlines");
    }

    [UnitTest]
    public void ForPublications_NamespacedDatasetName_KeepsLocalPart()
    {
        NameOf(Service("roads"), Dataset("topp:states")).Qualified.Should().Be("roads:states");
    }

    [UnitTest]
    public void ForPublications_BlankDatasetName_UsesDatasetId()
    {
        NameOf(Service("roads"), Dataset(" ")).LayerPart.Should().Be("res-1");
    }

    [UnitTest]
    public void ForPublications_ReservedServicePrefix_PrefixesUnderscore()
    {
        NameOf(Service("gml"), Dataset("parcels")).Qualified.Should().Be("_gml:parcels");
        NameOf(Service("xmlData"), Dataset("parcels")).Qualified.Should().Be("_xmlData:parcels");
    }

    [UnitTest]
    public void ForPublications_NamesThatReduceToTheSameLayerName_AppendDatasetIds()
    {
        var names = OgcLayerName.ForPublications(
            Service("roads"),
            [Published(Dataset("a b", "res-space")), Published(Dataset("a_b", "res-underscore")), Published(Dataset("bridges", "res-bridges"))]);

        names["pub-res-space"].Qualified.Should().Be("roads:a_b_res-space");
        names["pub-res-underscore"].Qualified.Should().Be("roads:a_b_res-underscore");
        names["pub-res-bridges"].Qualified.Should().Be("roads:bridges");
    }

    [UnitTest]
    public void ForPublications_NamespacedNamesWithTheSameLocalPart_AppendDatasetIds()
    {
        var names = OgcLayerName.ForPublications(
            Service("roads"),
            [Published(Dataset("a:roads", "res-a")), Published(Dataset("b:roads", "res-b"))]);

        names["pub-res-a"].LayerPart.Should().Be("roads_res-a");
        names["pub-res-b"].LayerPart.Should().Be("roads_res-b");
    }

    [UnitTest]
    public void ForPublications_PublicationsSharingAnIdentifier_ShareOneReadableName()
    {
        var dataset = Dataset("centerlines");

        var names = OgcLayerName.ForPublications(
            Service("roads"),
            [Published(dataset, "pub-feature"), OfType(Published(dataset, "pub-map"), MetadataV2LayerType.EsriMapLayer)]);

        names["pub-feature"].LayerPart.Should().Be("centerlines");
        names["pub-map"].LayerPart.Should().Be("centerlines");
    }

    [UnitTest]
    public void ForPublications_DatasetUnderTwoIdentifiers_NamesEachLayerWithItsIdentifier()
    {
        var dataset = Dataset("centerlines");

        var names = OgcLayerName.ForPublications(
            Service("roads"),
            [AsPrimary(Published(dataset, "pub-main", "0")), Published(dataset, "pub-alternate", "7")]);

        names["pub-main"].LayerPart.Should().Be("centerlines_0");
        names["pub-alternate"].LayerPart.Should().Be("centerlines_7");
    }

    [UnitTest]
    public void ForPublications_StacCollectionUnderItsOwnIdentifier_JoinsTheDatasetLayer()
    {
        var dataset = Dataset("centerlines");

        var names = OgcLayerName.ForPublications(
            Service("roads"),
            [Published(dataset, "pub-feature", "0"), OfType(Published(dataset, "pub-stac", "1"), MetadataV2LayerType.StacCollection)]);

        names["pub-feature"].LayerPart.Should().Be("centerlines");
        names["pub-stac"].LayerPart.Should().Be("centerlines");
    }

    [UnitTest]
    public void UniqueServicePrefixes_ServicesThatReduceToTheSamePrefix_AppendServiceIds()
    {
        var prefixes = OgcLayerName.UniqueServicePrefixes(
            [Service("city roads", "svc-space"), Service("city_roads", "svc-underscore"), Service("parks", "svc-parks")]);

        prefixes["svc-space"].Should().Be("city_roads_svc-space");
        prefixes["svc-underscore"].Should().Be("city_roads_svc-underscore");
        prefixes["svc-parks"].Should().Be("parks");
    }

    [UnitTest]
    public void UniqueServicePrefixes_ServicesThatShareAName_ShareOnePrefix()
    {
        var prefixes = OgcLayerName.UniqueServicePrefixes(
            [Service("test", "svc-test-feature"), Service("test", "svc-test-ogc"), Service("parks", "svc-parks")]);

        prefixes["svc-test-feature"].Should().Be("test");
        prefixes["svc-test-ogc"].Should().Be("test");
        prefixes["svc-parks"].Should().Be("parks");
    }

    private static OgcLayerName NameOf(MetadataV2Service service, MetadataV2Object dataset)
        => OgcLayerName.ForPublications(service, [Published(dataset)])[$"pub-{dataset.Metadata.Id}"];

    private static OgcPublishedLayer OfType(OgcPublishedLayer layer, MetadataV2LayerType type)
        => layer with { Publication = layer.Publication with { LayerTypeValue = type } };

    private static OgcPublishedLayer AsPrimary(OgcPublishedLayer layer)
        => layer with { Publication = layer.Publication with { IsPrimary = true } };

    private static OgcPublishedLayer Published(
        MetadataV2Object dataset,
        string? publicationId = null,
        string identifier = "0")
        => new(
            new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = publicationId ?? $"pub-{dataset.Metadata.Id}" },
                ObjectId = dataset.Metadata.Id,
                Identifier = new MetadataV2LayerIdentifier { Value = identifier, IsNumeric = true },
                LayerTypeValue = MetadataV2LayerType.OgcCollection,
            },
            dataset);

    private static MetadataV2Service Service(string name, string id = "svc-1")
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name } };

    private static MetadataV2Object Dataset(string name, string id = "res-1")
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name } };
}
