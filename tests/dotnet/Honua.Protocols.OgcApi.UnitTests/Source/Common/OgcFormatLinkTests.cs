// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Common;

public sealed class OgcFormatLinkTests
{
    private const string Items = "https://example.test/collections/1/items";

    [UnitTest]
    public void BuildFormatLinks_MixedQuery_EscapesAlternatesInOnePassAndRetainsRawSelf()
    {
        const string raw = "?F=json&Key=a+b&Key=%2B%26&skip=&bbox=1,2,3,4&name=%C3%A9%2Fx";
        const string prefix = Items + "?Key=a%20b%2C%2B%26&bbox=1%2C2%2C3%2C4&name=%C3%A9%2Fx&f=";
        var request = CountingRequest(raw);

        var links = OgcCommonUtilities.BuildFormatLinks(
            request, Items, MediaTypes.Json, OgcFeaturesUtilities.FeatureFormats, "Items");

        Assert.Equal(
            [
                Link.Create(Items + raw, "self", "application/json", "Items"),
                Link.Create(prefix + "geojson", "alternate", "application/geo+json", "GeoJSON"),
                Link.Create(prefix + "gml", "alternate", "application/gml+xml; version=3.2", "GML"),
                Link.Create(prefix + "csv", "alternate", "text/csv", "CSV"),
                Link.Create(prefix + "html", "alternate", "text/html", "HTML"),
            ],
            links.ToArray());
        _ = request.Query.Received(1).GetEnumerator();
    }

    [UnitTest]
    public void BuildFormatLinks_ReservedCharactersInKeys_RoundTripAsOneParameter()
    {
        const string raw = "?F=json&land%26use=x+z&land%26use=a%2Bb&off%3Dset=foo%23";
        var request = CountingRequest(raw);

        var links = OgcCommonUtilities.BuildFormatLinks(
            request, Items, MediaTypes.Json, OgcFeaturesUtilities.FeatureFormats, "Items");

        Assert.Equal(Items + raw, links[0].Href);
        Assert.All(links.Skip(1), link => Assert.StartsWith(
            Items + "?land%26use=x%20z%2Ca%2Bb&off%3Dset=foo%23&f=", link.Href, StringComparison.Ordinal));
        _ = request.Query.Received(1).GetEnumerator();
    }

    [UnitTest]
    public void AddAlternateLinks_OnlyFormatAndBlankValue_PreservesExistingAndEscapesNewFormatsOnce()
    {
        var request = CountingRequest("?f=json&empty=");
        var existing = Link.Create(Items, "collection");

        var links = OgcCommonUtilities.AddAlternateLinks(
            [existing], request, Items, "APPLICATION/JSON",
            [
                new("json", MediaTypes.Json, "JSON"),
                new("a b/+", "application/example", "Example"),
                new(" ", "application/default", "Default")
            ]);

        Assert.Same(existing, links[0]);
        Assert.Equal([Items, Items + "?f=a%20b%2F%2B", Items], links.Select(link => link.Href));
        _ = request.Query.Received(1).GetEnumerator();
    }

    [UnitTest]
    public void AppendTo_MiddlePage_PreservesRepeatedValuesAndEncodesQueryOnce()
    {
        var request = CountingRequest("?LIMIT=500&F=geojson&Offset=4&land%26use=a+b&land%26use=%2B%23&empty=");
        var links = ImmutableArray.CreateBuilder<Link>();
        const string prefix = Items + "?land%26use=a%20b&land%26use=%2B%23&limit=2&offset=";

        new OgcItemsPageLinks(request.Query, Items, MediaTypes.GeoJson).AppendTo(links, 2, (2, 6));

        Assert.Equal(
            [
                Link.Create(prefix + "2&f=geojson", "prev", MediaTypes.GeoJson, "Previous page"),
                Link.Create(prefix + "6&f=geojson", "next", MediaTypes.GeoJson, "Next page")
            ],
            links.ToArray());
        _ = request.Query.Received(1).GetEnumerator();
    }

    private static HttpRequest CountingRequest(string raw)
    {
        var original = new DefaultHttpContext().Request;
        original.QueryString = new QueryString(raw);
        var query = Substitute.For<IQueryCollection>();
        query.GetEnumerator().Returns(_ => original.Query.GetEnumerator());
        var request = Substitute.For<HttpRequest>();
        request.QueryString.Returns(original.QueryString);
        request.Query.Returns(query);
        return request;
    }
}
