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
    public void ForDatasets_PublishedServiceAndLayer_JoinsServiceAndLayerNames()
    {
        var name = NameOf(Service("r11h_svc"), Dataset("r11h_polys"));

        name.Qualified.Should().Be("r11h_svc:r11h_polys");
        name.ServicePart.Should().Be("r11h_svc");
        name.LayerPart.Should().Be("r11h_polys");
    }

    [UnitTest]
    public void ForDatasets_ServiceWithPublicName_UsesPublicName()
    {
        var service = Service("internal-name") with { PublicName = "roads" };

        NameOf(service, Dataset("centerlines")).Qualified.Should().Be("roads:centerlines");
    }

    [UnitTest]
    public void ForDatasets_NamesWithSpacesAndLeadingDigit_ReplaceCharactersXmlNamesCannotHold()
    {
        NameOf(Service("2024 Roads"), Dataset("Street Centerlines")).Qualified
            .Should().Be("_2024_Roads:Street_Centerlines");
    }

    [UnitTest]
    public void ForDatasets_NamespacedDatasetName_KeepsLocalPart()
    {
        NameOf(Service("roads"), Dataset("topp:states")).Qualified.Should().Be("roads:states");
    }

    [UnitTest]
    public void ForDatasets_BlankDatasetName_UsesDatasetId()
    {
        NameOf(Service("roads"), Dataset(" ")).LayerPart.Should().Be("res-1");
    }

    [UnitTest]
    public void ForDatasets_ReservedServicePrefix_PrefixesUnderscore()
    {
        NameOf(Service("gml"), Dataset("parcels")).Qualified.Should().Be("_gml:parcels");
        NameOf(Service("xmlData"), Dataset("parcels")).Qualified.Should().Be("_xmlData:parcels");
    }

    [UnitTest]
    public void ForDatasets_NamesThatReduceToTheSameLayerName_AppendDatasetIds()
    {
        var names = OgcLayerName.ForDatasets(
            Service("roads"),
            [Dataset("a b", "res-space"), Dataset("a_b", "res-underscore"), Dataset("bridges", "res-bridges")]);

        names["res-space"].Qualified.Should().Be("roads:a_b_res-space");
        names["res-underscore"].Qualified.Should().Be("roads:a_b_res-underscore");
        names["res-bridges"].Qualified.Should().Be("roads:bridges");
    }

    [UnitTest]
    public void ForDatasets_NamespacedNamesWithTheSameLocalPart_AppendDatasetIds()
    {
        var names = OgcLayerName.ForDatasets(
            Service("roads"),
            [Dataset("a:roads", "res-a"), Dataset("b:roads", "res-b")]);

        names["res-a"].LayerPart.Should().Be("roads_res-a");
        names["res-b"].LayerPart.Should().Be("roads_res-b");
    }

    [UnitTest]
    public void ForDatasets_DatasetListedTwice_KeepsItsReadableName()
    {
        var dataset = Dataset("centerlines");

        OgcLayerName.ForDatasets(Service("roads"), [dataset, dataset])["res-1"].LayerPart.Should().Be("centerlines");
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

    private static OgcLayerName NameOf(MetadataV2Service service, MetadataV2Object dataset)
        => OgcLayerName.ForDatasets(service, [dataset])[dataset.Metadata.Id];

    private static MetadataV2Service Service(string name, string id = "svc-1")
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name } };

    private static MetadataV2Object Dataset(string name, string id = "res-1")
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name } };
}
