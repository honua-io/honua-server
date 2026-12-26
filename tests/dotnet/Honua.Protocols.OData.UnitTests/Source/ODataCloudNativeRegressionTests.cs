// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters.OData;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataCloudNativeRegressionTests
{
    [Fact]
    public void CollectionContextUrl_WithExpansion_IdentifiesNavigationProperty()
    {
        ODataUtilityService.BuildContextUrl("https://example.test", "Features", false,
                select: "ObjectId", expand: "Landmarks")
            .Should().Be("https://example.test/odata/$metadata#Features(ObjectId,Landmarks())");
    }

    [Fact]
    public void EntityContextUrl_WithExpansion_IdentifiesNavigationProperty()
    {
        ODataUtilityService.BuildContextUrl("https://example.test", "Features", true,
                select: "ObjectId", expand: "Landmarks")
            .Should().Be("https://example.test/odata/$metadata#Features(ObjectId,Landmarks())/$entity");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NextLink_Bbox_PreservesWindow(bool useSkipToken)
    {
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Public:BaseUrl"] = "https://example.test" }).Build()).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/odata/Layers(4)/Features";
        context.Request.QueryString = new QueryString("?bbox=-123,37,-121,39");

        var link = ODataUtilityService.GenerateNextLink(
            context.Request, 2, 2, null, null, null, null, cursor: new ODataPageCursor { UseSkipToken = useSkipToken });

        QueryHelpers.ParseQuery(new Uri(link).Query)["bbox"].ToString()
            .Should().Be("-123,37,-121,39");
    }

    [Fact]
    public void NextLink_Search_PreservesSearchAndContinuationTop()
    {
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Public:BaseUrl"] = "https://example.test" }).Build()).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/odata/Layers(4)/Features";

        ODataUtilityService.TryGetContinuationTop(5000, 1000, out var continuationTop).Should().BeTrue();
        var link = ODataUtilityService.GenerateNextLink(
            context.Request,
            nextSkip: 1000,
            top: continuationTop,
            filter: "LayerId eq 4",
            select: null,
            orderby: null,
            count: true,
            search: "harbor");

        var query = QueryHelpers.ParseQuery(new Uri(link).Query);
        query["$search"].ToString().Should().Be("harbor");
        query["$skip"].ToString().Should().Be("1000");
        query["$top"].ToString().Should().Be("4000");
        query["$filter"].ToString().Should().Be("LayerId eq 4");
        query["$count"].ToString().Should().Be("true");
    }

    [Theory]
    [InlineData("")]
    [InlineData("?bbox=-125,35,-120,40")]
    public void SkipToken_BboxChangedOrRemoved_RejectsReuse(string nextQuery)
    {
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Public:BaseUrl"] = "https://example.test" }).Build()).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/odata/Layers(4)/Features";
        context.Request.QueryString = new QueryString("?bbox=-123,37,-121,39");
        var link = ODataUtilityService.GenerateNextLink(context.Request, 2, 2,
            null, null, null, null, cursor: new ODataPageCursor { UseSkipToken = true });
        var token = QueryHelpers.ParseQuery(new Uri(link).Query)["$skiptoken"].ToString();
        var validation = new ODataValidationService(
            new Honua.Core.Features.Validation.CommonQueryValidator(
                Microsoft.Extensions.Options.Options.Create(new Honua.Core.Configuration.LimitsOptions())),
            Microsoft.Extensions.Options.Options.Create(new Honua.Protocols.OData.ODataOptions()));
        ODataRequestValidation.TryParsePaging(context, validation, "2", null, token, null,
            out _, out _).Should().BeTrue();
        context.Request.QueryString = new QueryString(nextQuery);

        ODataRequestValidation.TryParsePaging(context, validation, "2", null, token, null,
            out _, out var error).Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Theory]
    [InlineData("POINT(12 34)")]
    [InlineData("POINT(-13630000 4540000)")]
    public void GeometryLiteral_WithoutSrid_RejectsAmbiguousCoordinates(string wkt)
    {
        var parse = () => new ODataFilterParser().Parse($"geo.intersects(Geometry, geometry'{wkt}')");
        parse.Should().Throw<ODataFilterParseException>().WithMessage("*SRID*");
    }

    [Fact]
    public async Task Apply_Count_BoundsProviderQuery()
    {
        var reader = Substitute.For<IFeatureReader>();
        var stream = Substitute.For<IStreamingFeatureStore>();
        FeatureQuery? observed = null;
        stream.StreamFeaturesAsync(41, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => { observed = call.Arg<FeatureQuery>(); return Features(1); });
        var handler = new ODataAggregationHandler(reader, stream, null!);

        await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(41, Resource(), "aggregate($count as n)") { BaseUrl = "https://example.test" },
            CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Value.Limit.Should().Be(10001);
    }

    [Theory]
    [InlineData("aggregate($count as n)")]
    [InlineData("groupby((ObjectId))")]
    public async Task Apply_TooManyRows_RejectsInsteadOfReturningPartialAggregate(string apply)
    {
        var stream = Substitute.For<IStreamingFeatureStore>();
        stream.StreamFeaturesAsync(41, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Features(10001));
        var handler = new ODataAggregationHandler(Substitute.For<IFeatureReader>(), stream, null!);

        var act = () => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(41, Resource(), apply) { BaseUrl = "https://example.test" },
            CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Core.Exceptions.ValidationException>().WithMessage("*10000*");
    }

    [Theory]
    [InlineData("aggregate($count as n)")]
    [InlineData("groupby((ObjectId))")]
    [InlineData("compute(ObjectId add 1 as n)")]
    public async Task Apply_NonStreamingProviderWithContinuation_RejectsIncompleteInput(string apply)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(41, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(3, [Feature.Create(1, null)], hasMoreResults: true));
        var handler = new ODataAggregationHandler(reader, null, null!, maxInputRows: 2);

        var act = () => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(41, Resource(), apply) { BaseUrl = "https://example.test" },
            CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Core.Exceptions.ValidationException>().WithMessage("*maximum input row count of 2*");
        await reader.Received().QueryAsync(41, Arg.Is<FeatureQuery>(query => query.Limit == 3),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_AggregateAboveMaxInputRows_UsesDatabaseStatisticsWithoutRowLimit()
    {
        var reader = Substitute.For<IFeatureReader>();
        FeatureQuery? captured = null;
        reader.QueryStatisticsAsync(41, Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(System.Collections.Immutable.ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["agg_0"] = 25000.0, ["agg_1"] = 12500L }));
        var stream = Substitute.For<IStreamingFeatureStore>();
        var handler = new ODataAggregationHandler(reader, stream, null!, maxInputRows: 10000);
        var resource = AmountResource();

        var result = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(41, resource, "aggregate(amount with sum as s, $count as n)") { BaseUrl = "https://example.test" },
            CancellationToken.None);

        captured.Should().NotBeNull();
        var query = captured!.Value;
        query.Limit.Should().BeNull();
        query.OutStatistics.Should().NotBeNull();
        query.OutStatistics!.Value.Should().HaveCount(2);
        query.OutStatistics.Value[0].StatisticType.Should().Be(StatisticType.Sum);
        query.OutStatistics.Value[0].OnStatisticField.Should().Be("amount");
        query.OutStatistics.Value[1].StatisticType.Should().Be(StatisticType.Count);
        var row = result.Value.Should().ContainSingle().Subject.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        row["s"].Should().Be(25000.0);
        row["n"].Should().Be(12500L);
        stream.DidNotReceiveWithAnyArgs().StreamFeaturesAsync(default, default!, default);
    }

    private static MetadataV2Object AmountResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "test" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields = [new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Double }]
    };

    private static MetadataV2Object Resource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "test" },
        Type = MetadataV2ObjectType.FeatureDataset
    };

    private static async IAsyncEnumerable<Feature> Features(int count)
    {
        await Task.CompletedTask;
        for (var i = 0; i < count; i++)
        {
            yield return Feature.Create(i, null);
        }
    }
}
