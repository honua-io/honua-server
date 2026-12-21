// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Common;

public sealed class OgcOffsetPagingTests
{
    private const string Path = "https://example.test/collections";

    [UnitTest]
    public void ResolveMaxLimit_WithConfiguredLimitsOptions_HonorsMaxPageSize()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .Configure<LimitsOptions>(static options => options.MaxPageSize = 250)
                .BuildServiceProvider()
        };

        OgcOffsetPaging.ResolveMaxLimit(context).Should().Be(250);
    }

    [UnitTest]
    public void Parse_LimitAboveMaximum_IsClampedWithoutError()
    {
        var (page, error) = OgcOffsetPaging.Parse(limit: 999, offset: 3, maxLimit: 250);

        error.Should().BeNull();
        page.Should().Be(new OgcPage(Limit: 250, Offset: 3));
    }

    [UnitTest]
    public void Parse_NoParameters_UsesTheSmallerOfDefaultAndMaximum()
    {
        OgcOffsetPaging.Parse(null, null, maxLimit: 1000).Page.Should().Be(new OgcPage(Limit: 10, Offset: 0));
        OgcOffsetPaging.Parse(null, null, maxLimit: 4).Page.Should().Be(new OgcPage(Limit: 4, Offset: 0));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(5, -1)]
    public void Parse_ValueBelowMinimum_ReturnsError(int limit, int offset)
        => OgcOffsetPaging.Parse(limit, offset, maxLimit: 100).Error.Should().NotBeNull();

    [UnitTest]
    public void BuildPageLinks_MiddlePage_PreservesOtherParametersInBothDirections()
    {
        var request = RequestWithQuery("?bbox=1,2,3,4&limit=5&offset=5");

        var links = OgcOffsetPaging.BuildPageLinks(
            request, new OgcPagedResult(Path, MediaTypes.Json, NumberMatched: 11), new OgcPage(5, 5)).ToArray();

        links.Select(link => link.Rel).Should().Equal("next", "prev");
        links.Should().OnlyContain(link => Uri.UnescapeDataString(link.Href).Contains("bbox=1,2,3,4"));
        links[0].Href.Should().Contain("offset=10");
        links[1].Href.Should().Contain("offset=0");
    }

    [UnitTest]
    public void BuildPageLinks_OffsetNearInt32Max_OmitsNextLinkWithoutOverflow()
    {
        var links = OgcOffsetPaging.BuildPageLinks(
            RequestWithQuery(string.Empty),
            new OgcPagedResult(Path, MediaTypes.Json, NumberMatched: 10),
            new OgcPage(1000, int.MaxValue)).ToArray();

        links.Should().ContainSingle().Which.Rel.Should().Be("prev");
        links[0].Href.Should().NotContain("offset=-");
    }

    private static HttpRequest RequestWithQuery(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        return context.Request;
    }
}
