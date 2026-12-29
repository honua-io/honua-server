// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    private static MetadataV2Object NumericResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "items" },
        Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point, SpatialReference = new MetadataV2SpatialReference { Srid = 4326 } },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "big", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "dec", Type = MetadataV2FieldType.Decimal },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
        ]
    };

    [UnitTheory]
    [InlineData("odata.continue-on-error")]
    [InlineData("continue-on-error")]
    public void HasContinueOnErrorPreference_MatchingTokens_ReturnsTrue(string prefer)
        => ODataUtilityService.HasContinueOnErrorPreference(prefer).Should().BeTrue();

    [UnitTheory]
    [InlineData("return=minimal")]
    [InlineData(null)]
    public void HasContinueOnErrorPreference_OtherValues_ReturnsFalse(string? prefer)
        => ODataUtilityService.HasContinueOnErrorPreference(prefer).Should().BeFalse();

    [UnitTest]
    public void WriteDeltaRow_OData40_UsesDeletedEntityFormat()
    {
        using var rowDoc = JsonDocument.Parse("""{"ObjectId":7,"LayerId":1,"@removed":{"reason":"changed"}}""");
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            ODataStreamingQueryHandler.WriteDeltaRow(writer, rowDoc.RootElement, ("https://example.test", 1, true, false));
        }

        using var output = JsonDocument.Parse(buffer.ToArray());
        var root = output.RootElement;
        root.GetProperty("@odata.context").GetString().Should().Be("https://example.test/odata/$metadata#Features/$deletedEntity");
        root.GetProperty("id").GetString().Should().Be("https://example.test/odata/Features(LayerId=1,ObjectId=7)");
        root.GetProperty("reason").GetString().Should().Be("changed");
        root.TryGetProperty("@removed", out _).Should().BeFalse();
    }

    [UnitTest]
    public void ComputeDeltaChanges_StringObjectId_HandlesIeee754Payload()
    {
        using var prev = JsonDocument.Parse("""[{"ObjectId":"9007199254740993","LayerId":1,"name":"a"}]""");
        using var curr = JsonDocument.Parse("""[{"ObjectId":"9007199254740993","LayerId":1,"name":"b"}]""");
        var changes = ODataStreamingQueryHandler.ComputeDeltaChanges([prev.RootElement[0]], [curr.RootElement[0]], 1);
        changes.Should().ContainSingle();
        changes[0].GetProperty("name").GetString().Should().Be("b");
    }

    [UnitTest]
    public void ODataBatchRequestItem_DeserializesIfMember()
    {
        var item = JsonSerializer.Deserialize(
            """{"id":"1","method":"GET","url":"Features(1)","if":"true"}""",
            ODataJsonContext.Default.ODataBatchRequestItem);
        item.Should().NotBeNull();
        item!.If.Should().NotBeNull();
    }

    [UnitTest]
    public void ODataApplyResultShaper_FilterRunsBeforeCountOrderAndPage()
    {
        var input = new ODataAggregationResult
        {
            Value =
            [
                new Dictionary<string, object?> { ["name"] = "a", ["total"] = 5 },
                new Dictionary<string, object?> { ["name"] = "b", ["total"] = 20 },
                new Dictionary<string, object?> { ["name"] = "c", ["total"] = 15 }
            ]
        };
        var schema = new ODataApplyResultSchema(
            new ParsedAggregation { Type = AggregationType.GroupBy, GroupByFields = ["name"], Aggregates = [new AggregateExpression { Field = "total", Function = "sum", Alias = "total" }] },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var queryService = CreateQueryService();
        var options = new ODataApplyResultOptions("total desc", new ODataResultPage(0, 1), ODataResultCount.Included)
        {
            Filter = "total gt 10",
            ApplyFilter = queryService.ApplyBasicFilter
        };
        var shaped = ODataApplyResultShaper.Shape(input, schema, options);
        shaped.Count.Should().Be(2);
        shaped.Value.Should().ContainSingle();
        ((Dictionary<string, object?>)shaped.Value[0])["name"].Should().Be("b");
    }

    [UnitTest]
    public async Task ProcessAggregationAsync_WithBbox_AttachesSpatialFilter()
    {
        var reader = Substitute.For<IFeatureReader>();
        FeatureQuery? captured = null;
        reader.QueryStatisticsAsync(1, Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["agg_0"] = 3L }));
        var handler = new ODataAggregationHandler(reader, Substitute.For<IStreamingFeatureStore>(), CreateQueryService());
        var bbox = BoundingBox.Create(-10, -10, 10, 10, 4326);

        await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, NumericResource(), "aggregate($count as n)")
            {
                BaseUrl = "https://example.test",
                PublicLayerId = 1,
                Bbox = bbox
            },
            CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Value.SpatialFilter.Should().NotBeNull();
    }

    [UnitTest]
    public async Task ProcessAggregationAsync_MinMax_PreservesExactDigits()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("big", 9007199254740993L).Add("dec", "12345678901234567890.123456789")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("big", 9007199254740992L).Add("dec", "12345678901234567890.123456788")));
        reader.QueryStatisticsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(default(ImmutableArray<IReadOnlyDictionary<string, object?>>));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items));
        var handler = new ODataAggregationHandler(reader, null, CreateQueryService());

        var result = await handler.ProcessAggregationAsync(
            new ODataAggregationRequest(
                1,
                NumericResource(),
                "aggregate(big with min as minBig, big with max as maxBig, dec with min as minDec, dec with max as maxDec)")
            { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None);

        var row = (Dictionary<string, object?>)result.Value[0];
        row["minBig"].Should().Be(9007199254740992L);
        row["maxBig"].Should().Be(9007199254740993L);
        row["minDec"].Should().Be("12345678901234567890.123456788");
        row["maxDec"].Should().Be("12345678901234567890.123456789");
    }

    [UnitTest]
    public async Task ODataQueryParameterAdapter_SelectComputedColumn_KeepsOperandFields()
    {
        var adapter = new ODataQueryParameterAdapter(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        var result = await adapter.ConvertAsync(
            new ODataQueryParameters { Compute = "a add b as total", Select = "total" },
            NumericResource());
        result.IsSuccess.Should().BeTrue();
        result.Query!.Value.OutFields.Should().NotBeNull();
        result.Query.Value.OutFields!.Value.Should().BeEquivalentTo(["a", "b"]);
    }

    [UnitTheory]
    [InlineData("rel($filter=a eq 1)")]
    [InlineData("rel($orderby=a)")]
    [InlineData("rel(badoption)")]
    public void ParseExpandRelationshipOptions_UnsupportedOption_Throws(string expand)
    {
        var act = () => ODataSearchService.ParseExpandRelationshipOptions(expand);
        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void ParseSearchExpression_Parentheses_PreservesGrouping()
    {
        var groups = ODataSearchService.ParseSearchExpression("(a OR b) AND c");
        groups.Should().HaveCount(2);
        groups[0].Select(t => t.term).Should().Equal(["a", "c"]);
        groups[1].Select(t => t.term).Should().Equal(["b", "c"]);

        var bad = () => ODataSearchService.ParseSearchExpression("(a OR b");
        bad.Should().Throw<ArgumentException>();

        var deep = new string('(', 40) + "a" + new string(')', 40);
        var tooDeep = () => ODataSearchService.ParseSearchExpression(deep);
        tooDeep.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void ODataComputeService_Round_UsesAwayFromZero()
    {
        ODataComputeService.TryParse("round(2.5) as pos, round(-2.5) as neg", out var exprs, out var err).Should().BeTrue(err);
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        ODataComputeService.ApplyCompute(row, exprs);
        row["pos"].Should().Be(3.0);
        row["neg"].Should().Be(-3.0);
    }

    [UnitTest]
    public void ODataFilter_DivAndDivByAndNegatedOr()
    {
        var service = CreateQueryService();
        var rows = new[]
        {
            new Dictionary<string, object?> { ["a"] = 5, ["b"] = 2 },
            new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 },
            new Dictionary<string, object?> { ["a"] = null, ["b"] = 2 }
        };
        service.ApplyBasicFilter(rows, "a div b eq 2").Should().ContainSingle(r => (int?)r["a"] == 5);
        service.ApplyBasicFilter(rows, "a divby b eq 2.5").Should().ContainSingle(r => (int?)r["a"] == 5);
        service.ApplyBasicFilter(rows, "not (a eq 1 or a eq 2)").Select(r => r["a"]).Should().BeEquivalentTo(new object?[] { 5, null });
    }

    [UnitTest]
    public void ODataFilter_NegatedInWithLongList_KeepsNullRowsAndAvoidsDepthLimit()
    {
        var service = CreateQueryService();
        var values = string.Join(", ", Enumerable.Range(1, 80));
        var rows = new[]
        {
            new Dictionary<string, object?> { ["a"] = 5 },
            new Dictionary<string, object?> { ["a"] = 80 },
            new Dictionary<string, object?> { ["a"] = 99 },
            new Dictionary<string, object?> { ["a"] = null }
        };

        service.ApplyBasicFilter(rows, $"not (a in ({values}))")
            .Select(r => r["a"])
            .Should().BeEquivalentTo(new object?[] { 99, null });
    }

    [UnitTest]
    public void ODataFilter_NegatedInWithNullLiteral_ExcludesNullRows()
    {
        var service = CreateQueryService();
        var rows = new[]
        {
            new Dictionary<string, object?> { ["a"] = 1 },
            new Dictionary<string, object?> { ["a"] = 5 },
            new Dictionary<string, object?> { ["a"] = null }
        };

        service.ApplyBasicFilter(rows, "not (a in (1, 2, null))")
            .Select(r => r["a"])
            .Should().BeEquivalentTo(new object?[] { 5 });
    }

    [UnitTest]
    public void ODataFilter_NegatedStringFunctions_LeaveOutNullRows()
    {
        var service = CreateQueryService();
        var rows = new[]
        {
            new Dictionary<string, object?> { ["name"] = "alpha" },
            new Dictionary<string, object?> { ["name"] = "beta" },
            new Dictionary<string, object?> { ["name"] = null }
        };

        service.ApplyBasicFilter(rows, "not contains(name, 'alp')")
            .Select(r => r["name"]).Should().BeEquivalentTo(new object?[] { "beta" });
        service.ApplyBasicFilter(rows, "not startswith(name, 'alp')")
            .Select(r => r["name"]).Should().BeEquivalentTo(new object?[] { "beta" });
        service.ApplyBasicFilter(rows, "not endswith(name, 'pha')")
            .Select(r => r["name"]).Should().BeEquivalentTo(new object?[] { "beta" });
    }

    [UnitTest]
    public void ODataFilter_LengthOnNull_PropagatesNull()
    {
        var service = CreateQueryService();
        var rows = new[]
        {
            new Dictionary<string, object?> { ["name"] = "alpha" },
            new Dictionary<string, object?> { ["name"] = "" },
            new Dictionary<string, object?> { ["name"] = null }
        };

        service.ApplyBasicFilter(rows, "length(name) eq null")
            .Select(r => r["name"]).Should().BeEquivalentTo(new object?[] { null });
        service.ApplyBasicFilter(rows, "not (length(name) eq 0)")
            .Select(r => r["name"]).Should().BeEquivalentTo(new object?[] { "alpha", null });
    }

    [UnitTest]
    public void Ieee754Compatible_MediaTypeAndWriteParsing()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Accept = "application/json;odata.metadata=minimal;IEEE754Compatible=true";
        ODataProtocolHeaders.IsIeee754Compatible(context.Request, null).Should().BeTrue();
        ODataUtilityService.GetODataContentType(context.Request, null).Should().Contain("IEEE754Compatible=true");

        using var doc = JsonDocument.Parse("""{"big":"9007199254740993"}""");
        var attrs = new Dictionary<string, object?> { ["big"] = doc.RootElement.GetProperty("big") };
        ODataExactNumbers.Read(attrs, NumericResource(), ODataNumberEncoding.Standard)["big"].Should().BeOfType<JsonElement>();
        ODataExactNumbers.Read(attrs, NumericResource(), ODataNumberEncoding.Ieee754Compatible)["big"].Should().Be(9007199254740993L);
    }

    [UnitTheory]
    [InlineData("10")]
    [InlineData(null)]
    public async Task Ieee754Compatible_BufferedFeaturePages_EncodeInt64DecimalAndCountAsStrings(string? top)
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, top: top, count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertCountAndFeatureRowEncodedAsStrings(doc.RootElement);
    }

    [UnitTest]
    public async Task Ieee754Compatible_SearchResponse_EncodesInt64DecimalAndCountAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, search: "alpha", count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertCountAndFeatureRowEncodedAsStrings(doc.RootElement);
    }

    [UnitTest]
    public async Task Ieee754Compatible_ApplyResponse_EncodesInt64DecimalAndCountAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(
            context,
            layerId: 1,
            apply: "groupby((name),aggregate(big with max as maxBig,dec with max as maxDec))",
            count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        var root = doc.RootElement;
        root.GetProperty("@odata.count").ValueKind.Should().Be(JsonValueKind.String);
        root.GetProperty("@odata.count").GetString().Should().Be("1");
        var row = root.GetProperty("value")[0];
        row.GetProperty("maxBig").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("maxBig").GetString().Should().Be("9007199254740993");
        row.GetProperty("maxDec").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("maxDec").GetString().Should().Be("12345678901234567.8901");
    }

    [UnitTest]
    public async Task Ieee754Compatible_SingleEntityResponse_EncodesInt64AndDecimalAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataCrudHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Features(1,9007199254740993)");

        var result = await handler.HandleGetSingleFeatureAsync(context, layerId: 1, objectId: 9007199254740993L);
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertFeatureRowEncodedAsStrings(doc.RootElement);
    }

    private static ODataQueryService CreateQueryService()
    {
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(filterService, Options.Create(new ODataOptions()), NullLogger<ODataQueryParameterAdapter>.Instance);
        return new ODataQueryService(filterService, adapter, Substitute.For<IQueryProcessor>());
    }
}
