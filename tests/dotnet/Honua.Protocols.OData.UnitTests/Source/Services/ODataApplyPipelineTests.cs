// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using NSubstitute;
using Xunit;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Apply")]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataApplyPipelineTests
{
    [Fact]
    public void SplitApplyTransforms_SplitsPipelineOnTopLevelSlash()
    {
        var segments = ODataAggregationHandler.SplitApplyTransforms(
            "filter(population gt 1000)/groupby((state), aggregate(population with sum as Total))");

        Assert.Equal(2, segments.Count);
        Assert.Equal("filter(population gt 1000)", segments[0]);
        Assert.Equal("groupby((state), aggregate(population with sum as Total))", segments[1]);
    }

    [Fact]
    public void SplitApplyTransforms_PreservesSlashesInsideParensAndQuotes()
    {
        // The geography literal and nested parens must not be split, even though a real WKT/CRS
        // value could contain characters the splitter scans past.
        const string apply =
            "filter(geo.intersects(Geometry, geography'SRID=4326;POLYGON((0 0,0 1,1 1,1 0,0 0))'))/groupby((gisacres))";

        var segments = ODataAggregationHandler.SplitApplyTransforms(apply);

        Assert.Equal(2, segments.Count);
        Assert.StartsWith("filter(geo.intersects(", segments[0], System.StringComparison.Ordinal);
        Assert.EndsWith("))", segments[0], System.StringComparison.Ordinal);
        Assert.Equal("groupby((gisacres))", segments[1]);
    }

    [Fact]
    public void SplitApplyTransforms_SingleTransform_ReturnsOneSegment()
    {
        var segments = ODataAggregationHandler.SplitApplyTransforms("aggregate($count as Total)");

        Assert.Single(segments);
        Assert.Equal("aggregate($count as Total)", segments[0]);
    }

    [Fact]
    public void ParseApplyExpression_FilterSegmentOfPipeline_ParsesFilterOnly()
    {
        // Parse each segment independently: the leading filter captures only its
        // expression, excluding the trailing groupby.
        var segments = ODataAggregationHandler.SplitApplyTransforms(
            "filter(gisacres gt 5)/groupby((gisacres))");

        var filter = ODataAggregationHandler.ParseApplyExpression(segments[0]);
        var groupby = ODataAggregationHandler.ParseApplyExpression(segments[1]);

        Assert.Equal(AggregationType.Filter, filter.Type);
        Assert.Equal("gisacres gt 5", filter.FilterExpression);
        Assert.Equal(AggregationType.GroupBy, groupby.Type);
    }

    [Fact]
    public void ParseApplyExpression_OverlongExpression_ThrowsArgumentException()
    {
        var oversized = "aggregate(" + new string('a', 5000) + " with sum as Total)";

        Assert.Throws<System.ArgumentException>(() => ODataAggregationHandler.SplitApplyTransforms(oversized));
        Assert.Throws<System.ArgumentException>(() => ODataAggregationHandler.ParseApplyExpression(oversized));
    }

    [Theory]
    [InlineData("\u0928\u093e\u092e")]
    [InlineData("\U00010400")]
    [InlineData("2020_pop")]
    public void ParseApplyExpression_AggregateNames_AcceptsEveryPublishedNameShape(string name)
    {
        var sum = Assert.Single(ODataAggregationHandler.ParseApplyExpression($"aggregate({name} with sum as {name})").Aggregates!.Value);
        var count = Assert.Single(ODataAggregationHandler.ParseApplyExpression($"aggregate($count as {name})").Aggregates!.Value);

        Assert.Equal((name, "sum", name), (sum.Field, sum.Function, sum.Alias));
        Assert.Equal(("*", "count", name), (count.Field, count.Function, count.Alias));
    }

    [Theory]
    [InlineData("pop-density with sum as Total")]
    [InlineData("population with sum as Total;")]
    [InlineData("\U0001F600 with sum as Total")]
    [InlineData("$count as \U0001F600")]
    public void ParseApplyExpression_AggregateNameOutsideTheIdentifierShape_ThrowsArgumentException(string aggregate)
        => Assert.Throws<ArgumentException>(() => ODataAggregationHandler.ParseApplyExpression($"aggregate({aggregate})"));

    [Theory]
    [InlineData("sum")]
    [InlineData("avg")]
    public async Task ProcessAggregationAsync_SumOrAvgOverflow_ReturnsNullInsteadOfInfinity(string function)
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("val", 1e308d)),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("val", 1e308d)));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        var queryService = new ODataQueryService(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());
        var handler = new ODataAggregationHandler(reader, streamingFeatureStore: null, queryService);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "val", Type = MetadataV2FieldType.Double }]
        };

        var result = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, resource, $"aggregate(val with {function} as Total)") { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None);

        var row = Assert.IsType<Dictionary<string, object?>>(Assert.Single(result.Value));
        Assert.Null(row["Total"]);
    }

    [Fact]
    public async Task ProcessAggregationAsync_NonCanonicalFieldCasing_GroupsAndAggregates()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("region", "west").Add("revenue", "1.00")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("region", "west").Add("revenue", "2.5")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        var queryService = new ODataQueryService(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());
        var handler = new ODataAggregationHandler(reader, streamingFeatureStore: null, queryService);
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "region", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "revenue", Type = MetadataV2FieldType.Decimal },
            ]
        };

        var result = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, resource, "groupby((REGION), aggregate(REVENUE with sum as total))") { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None);

        var row = Assert.IsType<Dictionary<string, object?>>(Assert.Single(result.Value));
        Assert.Equal("west", row["REGION"]);
        Assert.Equal(3.5m, Convert.ToDecimal(row["total"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ProcessAggregationAsync_LayerIdPseudoField_ResolvesPublicLayerId()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "a")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "b")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        var handler = CreateHandler(reader);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
        };

        var grouped = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "groupby((layerid))") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);
        var summed = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "aggregate(layerid with sum as total)") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);

        var groupRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(grouped.Value));
        Assert.Equal(7, groupRow["layerid"]);
        var sumRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(summed.Value));
        Assert.Equal(14d, Convert.ToDouble(sumRow["total"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ProcessAggregationAsync_LayerWithStoredLayerIdColumn_UsesPublicLayerIdConsistently()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("layerid", 100)),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("layerid", 200)));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        reader.QueryStatisticsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["agg_0"] = 300d }));
        var handler = CreateHandler(reader);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "layerid", Type = MetadataV2FieldType.Integer }]
        };

        var summed = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "aggregate(layerid with sum as total)") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);
        var distinct = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "aggregate(layerid with countdistinct as n)") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);
        var grouped = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "groupby((layerid))") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);

        var sumRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(summed.Value));
        Assert.Equal(14d, Convert.ToDouble(sumRow["total"], System.Globalization.CultureInfo.InvariantCulture));
        var distinctRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(distinct.Value));
        Assert.Equal(1L, Convert.ToInt64(distinctRow["n"], System.Globalization.CultureInfo.InvariantCulture));
        var groupRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(grouped.Value));
        Assert.Equal(7, groupRow["layerid"]);
        await reader.DidNotReceiveWithAnyArgs().QueryStatisticsAsync(default, default, default);
    }

    [Fact]
    public async Task ProcessAggregationAsync_LayerIdPseudoField_StreamingResolvesPublicLayerId()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "a")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "b")));
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsyncEnumerable(items));
        var handler = CreateHandler(reader, streamingStore);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
        };

        var grouped = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "groupby((layerid))") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);
        var summed = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "aggregate(layerid with sum as total)") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);

        var groupRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(grouped.Value));
        Assert.Equal(7, groupRow["layerid"]);
        var sumRow = Assert.IsType<Dictionary<string, object?>>(Assert.Single(summed.Value));
        Assert.Equal(14d, Convert.ToDouble(sumRow["total"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ProcessAggregationAsync_ComputeAndFilter_ResolveCaseInsensitiveObjectIdAndLayerId()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 1L).Add("layerid", 99).Add("name", "a")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 2L).Add("layerid", 99).Add("name", "b")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        var handler = CreateHandler(reader);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
        };

        var computed = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "compute(layerid add 1 as nextLayer,objectid add 10 as nextObj)") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);
        var filtered = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(99, resource, "filter(name eq 'a')") { BaseUrl = "https://example.test", PublicLayerId = 7 },
            CancellationToken.None);

        var computedRow = Assert.IsType<Dictionary<string, object?>>(computed.Value[0]);
        Assert.Equal(7, computedRow["LayerId"]);
        Assert.Equal(8d, Convert.ToDouble(computedRow["nextLayer"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(11d, Convert.ToDouble(computedRow["nextObj"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Single(computedRow.Keys, k => k.Equals("objectid", StringComparison.OrdinalIgnoreCase));
        Assert.Single(computedRow.Keys, k => k.Equals("layerid", StringComparison.OrdinalIgnoreCase));

        var filteredRows = filtered.Value.Cast<Dictionary<string, object?>>().ToList();
        Assert.Single(CreateQueryService().ApplyBasicFilter(filteredRows, "objectid eq 1"));
    }

    [Fact]
    public async Task ProcessAggregationAsync_InvalidComputeExpression_ThrowsValidationException()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer }]
        };
        var parsed = ODataAggregationHandler.ParseApplyExpression("compute(population plus 2 as x)");
        var validateError = Assert.Throws<ValidationException>(() => ODataApplyFieldRules.Validate(parsed, resource));
        Assert.Contains("population plus 2 as x", validateError.Message, StringComparison.Ordinal);

        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("population", 10)));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, items));
        var handler = CreateHandler(reader);

        var processError = await Assert.ThrowsAsync<ValidationException>(() => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, resource, "compute(population plus 2 as x)") { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None));
        Assert.Contains("population plus 2 as x", processError.Message, StringComparison.Ordinal);

        var collideError = await Assert.ThrowsAsync<ValidationException>(() => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, resource, "compute(population div 1000 as Population)") { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None));
        Assert.Contains("Population", collideError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("aggregate(geometry with count as n)", "geometry")]
    [InlineData("groupby((geometry))", "geometry")]
    [InlineData("aggregate(Geometry with countdistinct as n)", "Geometry")]
    public void Validate_GeometryPseudoField_ThrowsUnknownField(string apply, string field)
    {
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer }]
        };
        var parsed = ODataAggregationHandler.ParseApplyExpression(apply);

        var error = Assert.Throws<ValidationException>(() => ODataApplyFieldRules.Validate(parsed, resource));
        Assert.Contains($"Unknown field '{field}'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("groupby((state),aggregate(population with sum as state))", "state")]
    [InlineData("groupby((state),aggregate(population with sum as STATE))", "STATE")]
    [InlineData("aggregate(population with sum as X,area with sum as X)", "X")]
    [InlineData("compute(population add 1 as dup,population mul 2 as dup)", "dup")]
    [InlineData("compute(population div 1000 as Population)", "Population")]
    [InlineData("compute(population add 1 as objectid)", "objectid")]
    [InlineData("compute(population add 1 as LayerId)", "LayerId")]
    [InlineData("compute(population add 1 as geometry)", "geometry")]
    public void Validate_DuplicateOrCollidingApplyAliases_ThrowsValidationException(string apply, string alias)
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "state", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double }
            ]
        };
        var parsed = ODataAggregationHandler.ParseApplyExpression(apply);

        var error = Assert.Throws<ValidationException>(() => ODataApplyFieldRules.Validate(parsed, resource));
        Assert.Contains(alias, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static ODataQueryService CreateQueryService()
        => new(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());

    private static ODataAggregationHandler CreateHandler(
        IFeatureReader reader,
        IStreamingFeatureStore? streamingFeatureStore = null)
        => new(reader, streamingFeatureStore, CreateQueryService());

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(ImmutableArray<Feature> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }
}
