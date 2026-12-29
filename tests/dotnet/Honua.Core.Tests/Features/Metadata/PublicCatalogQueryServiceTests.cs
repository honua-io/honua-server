// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Core.Tests.Features.Metadata.PublicCatalogTestFixtures;

namespace Honua.Core.Tests.Features.Metadata;

[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.Query)]
public sealed class PublicCatalogQueryServiceTests
{
    [UnitTest]
    public void LayerAdvertised_DefaultsToTrueWhenOmittedAndPreservesFalseInJson()
    {
        var omittedJson = """{"metadata":{"id":"pub-1","name":"layer1"},"objectId":"res-1","serviceId":"svc-1"}""";
        var omitted = JsonSerializer.Deserialize(omittedJson, MetadataV2JsonContext.Default.MetadataV2Layer)!;
        omitted.Advertised.Should().BeTrue();
        omitted.IsAdvertised().Should().BeTrue();

        var hiddenJson = """{"metadata":{"id":"pub-2","name":"layer2"},"objectId":"res-1","serviceId":"svc-1","advertised":false}""";
        var hidden = JsonSerializer.Deserialize(hiddenJson, MetadataV2JsonContext.Default.MetadataV2Layer)!;
        hidden.Advertised.Should().BeFalse();
        hidden.IsAdvertised().Should().BeFalse();

        var roundtripped = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(hidden, MetadataV2JsonContext.Default.MetadataV2Layer),
            MetadataV2JsonContext.Default.MetadataV2Layer)!;
        roundtripped.Advertised.Should().BeFalse();
    }

    [UnitTest]
    public void Search_AnonymousCaller_SeesOnlyPublicAdvertisedItemsAndLeakFreeFacets()
    {
        var result = SearchFor(Anonymous(), new PublicCatalogQuery());

        result.IsCatalogClosed.Should().BeFalse();
        result.Items.Select(static item => item.Id).Should().BeEquivalentTo(["svc-open", "pub-parcels", "folder-open"]);
        result.TotalMatched.Should().Be(3);

        result.Facets.Types.Should().BeEquivalentTo(
        [
            new PublicCatalogFacetBucket("folder", 1),
            new PublicCatalogFacetBucket("layer", 1),
            new PublicCatalogFacetBucket("service", 1),
        ]);
        result.Facets.Folders.Should().ContainSingle(bucket => bucket.Value == "OpenData" && bucket.Count == 3);
        result.Facets.Owners.Should().ContainSingle(bucket => bucket.Value == "City GIS" && bucket.Count == 3);
        result.Facets.Tags.Select(static bucket => bucket.Value)
            .Should().NotContain("restricted-tag")
            .And.NotContain("classified")
            .And.NotContain("operations")
            .And.NotContain("internal");

        result.Items.Single(static item => item.Kind == PublicCatalogItemKinds.Folder).ServiceCount.Should().Be(1);
    }

    [UnitTest]
    public void Search_SignedInAndEntitledCallers_ExpandVisibilityAndFacetCountsWithoutLeaking()
    {
        var signedIn = SearchFor(SignedIn("unrelated-role"), new PublicCatalogQuery());
        signedIn.Items.Select(static item => item.Id)
            .Should().Contain("svc-open").And.Contain("pub-parcels")
            .And.Contain("svc-org").And.Contain("pub-org").And.Contain("folder-open")
            .And.NotContain("svc-restricted").And.NotContain("pub-restricted")
            .And.NotContain("folder-restricted").And.NotContain("pub-hidden").And.NotContain("svc-hidden-only");
        signedIn.Facets.Owners.Should().NotContain(bucket => bucket.Value == "Security Team");
        signedIn.Facets.Folders.Should().NotContain(bucket => bucket.Value == "RestrictedOps");

        var entitled = SearchFor(SignedIn(EntitledRole), new PublicCatalogQuery());
        entitled.Items.Select(static item => item.Id)
            .Should().Contain("svc-restricted").And.Contain("pub-restricted").And.Contain("folder-restricted")
            .And.NotContain("pub-hidden").And.NotContain("svc-hidden-only");
        entitled.Facets.Owners.Should().Contain(bucket => bucket.Value == "Security Team" && bucket.Count == 3);
        entitled.Facets.Folders.Should().Contain(bucket => bucket.Value == "RestrictedOps" && bucket.Count == 3);
    }

    [UnitTest]
    public void GetServiceDetail_ProjectsAllEnabledProtocolLinksAndRespectsLayerOverridesAndManifest()
    {
        var detail = CreateService().GetServiceDetail(new PublicCatalogServiceDetailRequest
        {
            Snapshot = BuildRichGraphSnapshot(),
            Principal = Anonymous(),
            BaseUrl = BaseUrl,
            ServiceId = "svc-open",
            EnabledServerProtocols = EnabledProtocolsExcludingStac(),
        });

        detail.Service.Should().NotBeNull();
        var item = detail.Service!;
        item.Title.Should().Be("Open Parcels Service");
        item.FolderPath.Should().Be("OpenData");
        item.Owner.Should().Be("City GIS");
        item.Layers.Should().ContainSingle(layer => layer.Id == "pub-parcels");

        // Wfs20 is disabled on the only advertised layer; Stac is excluded by EnabledServerProtocols.
        item.Protocols.Should().BeEquivalentTo(ExpectedOpenParcelsProtocols());
        item.Protocols.Should().NotContain(ServiceProtocols.Wfs20).And.NotContain(ServiceProtocols.Stac);
        AssertOpenParcelsLayerLinks(item.Layers![0].ProtocolLinks);
    }

    [UnitTest]
    public void GetServiceDetail_HiddenOnlyOrRestrictedService_ReturnsNull()
    {
        var service = CreateService();
        var snapshot = BuildRichGraphSnapshot();

        var hiddenOnly = service.GetServiceDetail(new PublicCatalogServiceDetailRequest
        {
            Snapshot = snapshot,
            Principal = Anonymous(),
            BaseUrl = BaseUrl,
            ServiceId = "svc-hidden-only",
        });
        hiddenOnly.Service.Should().BeNull();

        var restricted = service.GetServiceDetail(new PublicCatalogServiceDetailRequest
        {
            Snapshot = snapshot,
            Principal = Anonymous(),
            BaseUrl = BaseUrl,
            ServiceId = "svc-restricted",
        });
        restricted.Service.Should().BeNull();
    }

    [UnitTest]
    public void Search_BboxAndDatetimeFilters_ReturnOnlyMatchingItems()
    {
        var parsedBbox = PublicCatalogQueryParser.Parse(new Dictionary<string, IReadOnlyList<string>>
        {
            ["bbox"] = ["-74.2,40.5,-73.7,41.0"],
            ["datetime"] = ["2024-06-01T00:00:00Z/2024-08-01T00:00:00Z"],
            ["type"] = ["layer"],
        });
        parsedBbox.IsSuccess.Should().BeTrue();

        var filtered = SearchFor(SignedIn(EntitledRole), parsedBbox.Query!);
        filtered.Items.Should().ContainSingle(item => item.Id == "pub-restricted");
    }

    [UnitTest]
    public void Search_CursorPaging_ReturnsDeterministicNonOverlappingPages()
    {
        var entitled = SignedIn(EntitledRole);
        var page1 = SearchFor(entitled, new PublicCatalogQuery { Limit = 2 });
        page1.Items.Should().HaveCount(2);
        page1.NextCursor.Should().NotBeNullOrEmpty();

        var parsedCursor = PublicCatalogQueryParser.ParseContinuationToken(page1.NextCursor);
        parsedCursor.IsValid.Should().BeTrue();

        var page2 = SearchFor(entitled, new PublicCatalogQuery { Limit = 2, Cursor = parsedCursor.Cursor });
        page2.Items.Should().HaveCount(2);
        page2.Items.Select(static i => i.Id).Should().NotIntersectWith(page1.Items.Select(static i => i.Id));
    }

    [UnitTheory]
    [InlineData("bbox", "10,20,5,30")]
    [InlineData("bbox", "not-a-bbox")]
    [InlineData("datetime", "2026-05-01T00:00:00Z/2025-01-01T00:00:00Z")]
    [InlineData("datetime", "../..")]
    [InlineData("type", "unknown")]
    [InlineData("protocol", "nonexistent-proto")]
    [InlineData("limit", "51")]
    [InlineData("limit", "0")]
    [InlineData("cursor", "!!!not-base64!!!")]
    [InlineData("sort", "invalid")]
    public void Parse_InvalidQueryParameters_FailsWithClearError(string key, string value)
    {
        var result = PublicCatalogQueryParser.Parse(new Dictionary<string, IReadOnlyList<string>>
        {
            [key] = [value],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void Search_ClosedForAnonymous_ClosesAnonymousButAllowsAuthenticated()
    {
        var service = CreateService();
        var snapshot = BuildRichGraphSnapshot();

        var anonymous = service.Search(new PublicCatalogSearchRequest
        {
            Snapshot = snapshot,
            Principal = Anonymous(),
            BaseUrl = BaseUrl,
            Query = new PublicCatalogQuery(),
            AccessMode = PublicCatalogAccessMode.ClosedForAnonymous,
        });
        anonymous.IsCatalogClosed.Should().BeTrue();
        anonymous.Items.Should().BeEmpty();

        var authenticated = service.Search(new PublicCatalogSearchRequest
        {
            Snapshot = snapshot,
            Principal = SignedIn(),
            BaseUrl = BaseUrl,
            Query = new PublicCatalogQuery(),
            AccessMode = PublicCatalogAccessMode.ClosedForAnonymous,
        });
        authenticated.IsCatalogClosed.Should().BeFalse();
        authenticated.Items.Should().NotBeEmpty();
    }

    private static PublicCatalogSearchResponse SearchFor(ClaimsPrincipal principal, PublicCatalogQuery query)
        => CreateService().Search(new PublicCatalogSearchRequest
        {
            Snapshot = BuildRichGraphSnapshot(),
            Principal = principal,
            BaseUrl = BaseUrl,
            Query = query,
        });

    private static HashSet<string> EnabledProtocolsExcludingStac() => new(StringComparer.OrdinalIgnoreCase)
    {
        ServiceProtocols.FeatureServer,
        ServiceProtocols.MapServer,
        ServiceProtocols.VectorTileServer,
        ServiceProtocols.OgcFeatures,
        ServiceProtocols.OgcApiTiles,
        ServiceProtocols.OgcApiMaps,
        ServiceProtocols.Wms,
        ServiceProtocols.Wmts,
        ServiceProtocols.Wfs20,
    };

    private static string[] ExpectedOpenParcelsProtocols() =>
    [
        ServiceProtocols.FeatureServer,
        ServiceProtocols.MapServer,
        ServiceProtocols.VectorTileServer,
        ServiceProtocols.OgcFeatures,
        ServiceProtocols.OgcApiTiles,
        ServiceProtocols.OgcApiMaps,
        ServiceProtocols.Wms,
        ServiceProtocols.Wmts,
    ];

    private static void AssertOpenParcelsLayerLinks(IReadOnlyList<PublicCatalogProtocolLink> layerLinks)
    {
        layerLinks.Should().Contain(link => link.Href == $"{BaseUrl}/rest/services/OpenData/OpenParcels/FeatureServer/0");
        layerLinks.Should().Contain(link => link.Href == $"{BaseUrl}/ogc/features/collections/parcels");
        layerLinks.Should().Contain(link => link.Href == $"{BaseUrl}/ogc/tiles/collections/parcels");
        layerLinks.Should().Contain(link => link.Href == $"{BaseUrl}/ogc/maps/collections/parcels");
        layerLinks.Should().Contain(link => link.Href == $"{BaseUrl}/tiles/10/tile.json");
        layerLinks.Should().NotContain(link => link.Protocol == ServiceProtocols.Wfs20);
        layerLinks.Should().NotContain(link => link.Protocol == ServiceProtocols.Stac);
    }
}
