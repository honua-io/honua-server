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
    public void For_PublishedServiceAndLayer_JoinsServiceAndLayerNames()
    {
        var name = OgcLayerName.For(Service("r11h_svc"), Dataset("r11h_polys"));

        name.Qualified.Should().Be("r11h_svc:r11h_polys");
        name.ServicePart.Should().Be("r11h_svc");
        name.LayerPart.Should().Be("r11h_polys");
    }

    [UnitTest]
    public void For_ServiceWithPublicName_UsesPublicName()
    {
        var service = Service("internal-name") with { PublicName = "roads" };

        OgcLayerName.For(service, Dataset("centerlines")).Qualified.Should().Be("roads:centerlines");
    }

    [UnitTest]
    public void For_NamesWithSpacesAndLeadingDigit_ReplaceCharactersXmlNamesCannotHold()
    {
        OgcLayerName.For(Service("2024 Roads"), Dataset("Street Centerlines")).Qualified
            .Should().Be("_2024_Roads:Street_Centerlines");
    }

    [UnitTest]
    public void For_NamespacedDatasetName_KeepsLocalPart()
    {
        OgcLayerName.For(Service("roads"), Dataset("topp:states")).Qualified.Should().Be("roads:states");
    }

    [UnitTest]
    public void For_BlankDatasetName_UsesDatasetId()
    {
        OgcLayerName.For(Service("roads"), Dataset(" ")).LayerPart.Should().Be("res-1");
    }

    [UnitTest]
    public void For_ReservedServicePrefix_PrefixesUnderscore()
    {
        OgcLayerName.For(Service("gml"), Dataset("parcels")).Qualified.Should().Be("_gml:parcels");
        OgcLayerName.For(Service("xmlData"), Dataset("parcels")).Qualified.Should().Be("_xmlData:parcels");
    }

    private static MetadataV2Service Service(string name)
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = name } };

    private static MetadataV2Object Dataset(string name)
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = name } };
}
