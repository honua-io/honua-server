// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Caching;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
public sealed class ClassifiedRendererDelimiterBoundsTests
{
    private const string ServiceId = "test-service";
    private const int LayerId = 0;

    [UnitTest]
    public void ResolveFieldDelimiter_MissingOrEmpty_DefaultsToComma()
    {
        using var missingDoc = JsonDocument.Parse("{}");
        using var emptyDoc = JsonDocument.Parse("""{"fieldDelimiter":""}""");

        FeatureServerQueryHandler.ResolveFieldDelimiter(missingDoc.RootElement).Should().Be((",", null));
        FeatureServerQueryHandler.ResolveFieldDelimiter(emptyDoc.RootElement).Should().Be((",", null));
    }

    [UnitTest]
    public void ResolveFieldDelimiter_WithinLimit_ReturnsDelimiter()
    {
        var allowed = new string('|', FeatureServerQueryHandler.MaxFieldDelimiterLength);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { fieldDelimiter = allowed }));

        FeatureServerQueryHandler.ResolveFieldDelimiter(doc.RootElement).Should().Be((allowed, null));
    }

    [UnitTest]
    public void ResolveFieldDelimiter_ExceedingLimit_ReturnsError()
    {
        var tooLong = new string('|', FeatureServerQueryHandler.MaxFieldDelimiterLength + 1);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { fieldDelimiter = tooLong }));

        var (_, error) = FeatureServerQueryHandler.ResolveFieldDelimiter(doc.RootElement);

        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void BuildNaturalBreaks_FewerDistinctValuesThanBreakCount_ReturnsDistinctValuesWithoutThrowing()
    {
        var twoDistinct = FeatureServerQueryHandler.BuildNaturalBreaks([1d, 1d, 1d, 1d, 1d, 5d], 5);
        twoDistinct.Should().Equal(1d, 5d);

        var threeDistinct = FeatureServerQueryHandler.BuildNaturalBreaks(
            [.. Enumerable.Repeat(1d, 10), .. Enumerable.Repeat(2d, 10), .. Enumerable.Repeat(3d, 10)],
            5);
        threeDistinct.Should().Equal(1d, 2d, 3d);

        var allSame = FeatureServerQueryHandler.BuildNaturalBreaks([7d, 7d, 7d, 7d, 7d, 7d], 5);
        allSame.Should().Equal(7d);
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_NormalizedClassBreaks_FiltersNullValuesInQuery()
    {
        FeatureQuery? capturedQuery = null;
        var reader = CreateStatsReader(countValue: 2d, minValue: 10d, maxValue: 30d);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedQuery = call.Arg<FeatureQuery>();
                return QueryResult<Feature>.Create(2, CreateNormalizedFeatures(), hasMoreResults: false);
            });

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"classBreaksDef","classificationField":"population","normalizationField":"area","classificationMethod":"esriClassifyEqualInterval","breakCount":2}""");

        responseDoc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.SqlFilter.Should().NotBeNull();
        capturedQuery.Value.SqlFilter!.Sql.Should().Contain("\"population\" IS NOT NULL");
        capturedQuery.Value.SqlFilter.Sql.Should().Contain("\"area\" IS NOT NULL");
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_NormalizedClassBreaks_WhenHasMoreResults_ReturnsBadRequest()
    {
        var reader = CreateStatsReader(countValue: 2d, minValue: 10d, maxValue: 30d);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, CreateNormalizedFeatures(), hasMoreResults: true));

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"classBreaksDef","classificationField":"population","normalizationField":"area","classificationMethod":"esriClassifyEqualInterval","breakCount":2}""");

        AssertClassificationLimitError(responseDoc);
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_QuantileClassBreaks_FiltersNullsAndRejectsHasMoreResults()
    {
        FeatureQuery? capturedQuery = null;
        var reader = CreateStatsReader(countValue: 2d, minValue: 10d, maxValue: 30d);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedQuery = call.Arg<FeatureQuery>();
                return QueryResult<Feature>.Create(2, CreateNormalizedFeatures(), hasMoreResults: true);
            });

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"classBreaksDef","classificationField":"population","classificationMethod":"esriClassifyQuantile","breakCount":2}""");

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.SqlFilter.Should().NotBeNull();
        capturedQuery.Value.SqlFilter!.Sql.Should().Contain("\"population\" IS NOT NULL");
        AssertClassificationLimitError(responseDoc);
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_UniqueValues_DistinguishesNullAndSpace()
    {
        var empty = ImmutableDictionary<string, object?>.Empty;
        ImmutableArray<Feature> features =
        [
            Feature.Create(1, null, empty.Add("category", null)),
            Feature.Create(2, null, empty.Add("category", " "))
        ];
        var reader = CreateQueryReader(features);

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"uniqueValueDef","uniqueValueFields":["category"]}""");

        var values = ReadUniqueValues(responseDoc.RootElement);
        values.Should().BeEquivalentTo(["", " "]);
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_UniqueValues_DistinguishesUnitSeparatorTuples()
    {
        var empty = ImmutableDictionary<string, object?>.Empty;
        ImmutableArray<Feature> features =
        [
            Feature.Create(1, null, empty.Add("category", "a\u001Fb").Add("subcategory", "c")),
            Feature.Create(2, null, empty.Add("category", "a").Add("subcategory", "b\u001Fc"))
        ];
        var reader = CreateQueryReader(features);

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"uniqueValueDef","uniqueValueFields":["category","subcategory"],"fieldDelimiter":"|"}""");

        var values = ReadUniqueValues(responseDoc.RootElement);
        values.Should().BeEquivalentTo(["a\u001Fb|c", "a|b\u001Fc"]);
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_UniqueValues_PreservesSchemaFieldCasing()
    {
        FeatureQuery? capturedQuery = null;
        var empty = ImmutableDictionary<string, object?>.Empty;
        ImmutableArray<Feature> features =
        [
            Feature.Create(1, null, empty.Add("category", "residential")),
            Feature.Create(2, null, empty.Add("category", "commercial"))
        ];
        var reader = CreateQueryReader(features, query => capturedQuery = query);

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"uniqueValueDef","uniqueValueFields":["CATEGORY"]}""");

        responseDoc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        responseDoc.RootElement.GetProperty("field1").GetString().Should().Be("category");
        ReadUniqueValues(responseDoc.RootElement).Should().BeEquivalentTo(["residential", "commercial"]);
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutFields.Should().NotBeNull();
        capturedQuery.Value.OutFields!.Value.Should().Contain("category");
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_ClassBreaks_PreservesSchemaFieldCasing()
    {
        FeatureQuery? capturedQuery = null;
        var empty = ImmutableDictionary<string, object?>.Empty;
        ImmutableArray<Feature> features =
        [
            Feature.Create(1, null, empty.Add("population", 100d)),
            Feature.Create(2, null, empty.Add("population", 200d))
        ];
        var reader = CreateStatsReader(countValue: 2d, minValue: 100d, maxValue: 200d);
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedQuery = call.Arg<FeatureQuery>();
                return QueryResult<Feature>.Create(features.Length, features, hasMoreResults: false);
            });

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"classBreaksDef","classificationField":"POPULATION","classificationMethod":"esriClassifyQuantile","breakCount":2}""");

        responseDoc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        responseDoc.RootElement.GetProperty("field").GetString().Should().Be("population");
        responseDoc.RootElement.GetProperty("classBreakInfos").GetArrayLength().Should().Be(2);
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.OutFields.Should().NotBeNull();
        capturedQuery.Value.OutFields!.Value.Should().Contain("population");
    }

    [UnitTest]
    public async Task HandleGenerateClassifiedRendererAsync_UniqueValues_Exceeding256DistinctValues_ReturnsBadRequest()
    {
        var empty = ImmutableDictionary<string, object?>.Empty;
        var features = Enumerable.Range(0, 257)
            .Select(i => Feature.Create(i + 1, null, empty.Add("category", $"cat-{i.ToString(CultureInfo.InvariantCulture)}")))
            .ToImmutableArray();
        var reader = CreateQueryReader(features);

        using var responseDoc = await ExecuteClassificationAsync(
            reader,
            """{"type":"uniqueValueDef","uniqueValueFields":["category"]}""");

        var error = responseDoc.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetRawText().Should().Contain("does not support more than 256 distinct values");
    }

    private static void AssertClassificationLimitError(JsonDocument response)
    {
        var error = response.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetRawText().Should().Contain("classification does not support layers with more than");
    }

    private static string[] ReadUniqueValues(JsonElement root)
        => root.GetProperty("uniqueValueInfos")
            .EnumerateArray()
            .Select(static item => item.GetProperty("value").GetString() ?? string.Empty)
            .ToArray();

    private static IFeatureReader CreateStatsReader(double countValue, double minValue, double maxValue)
    {
        var reader = Substitute.For<IFeatureReader>();
        IReadOnlyDictionary<string, object?> statsRow = new Dictionary<string, object?>
        {
            ["count_value"] = countValue,
            ["min_value"] = minValue,
            ["max_value"] = maxValue,
            ["avg_value"] = (minValue + maxValue) / 2d,
            ["stddev_value"] = 5d
        };
        reader.QueryStatisticsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(statsRow));
        return reader;
    }

    private static ImmutableArray<Feature> CreateNormalizedFeatures()
    {
        var empty = ImmutableDictionary<string, object?>.Empty;
        return
        [
            Feature.Create(1, null, empty.Add("population", 200d).Add("area", 100d)),
            Feature.Create(2, null, empty.Add("population", 300d).Add("area", 10d))
        ];
    }

    private static IFeatureReader CreateQueryReader(
        ImmutableArray<Feature> features,
        Action<FeatureQuery>? onQuery = null)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onQuery?.Invoke(call.Arg<FeatureQuery>());
                return QueryResult<Feature>.Create(features.Length, features, hasMoreResults: false);
            });
        return reader;
    }

    private static async Task<JsonDocument> ExecuteClassificationAsync(IFeatureReader reader, string classificationJson)
    {
        var (handler, context) = CreateHandlerAndContext(reader);
        using var defDoc = JsonDocument.Parse(classificationJson);
        var result = await handler.HandleGenerateClassifiedRendererAsync(
            ServiceId,
            LayerId,
            new FeatureServerQueryHandler.RendererClassification(defDoc.RootElement, Where: null),
            MetadataV2GeometryType.Polygon,
            context,
            CancellationToken.None);

        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private static (FeatureServerQueryHandler Handler, DefaultHttpContext Context) CreateHandlerAndContext(
        IFeatureReader reader)
    {
        var snapshot = BuildLayerSnapshot();
        var validator = CreateResourceValidator(snapshot);
        var filterService = CreateNotNullFilterService();
        var executor = new FeatureServerQueryExecutor(
            reader,
            Substitute.For<IStreamingFeatureStore>(),
            new StreamingQueryFormatter(Options.Create(new LimitsOptions())));
        var deps = new FeatureServerQueryDependencies(
            validator,
            Substitute.For<IFeatureServerQueryServices>(),
            filterService,
            executor,
            Substitute.For<IQueryParameterAdapter<GeoServicesQueryRequest>>(),
            Substitute.For<IQueryProcessor>(),
            Substitute.For<IResponseCache>(),
            Substitute.For<IETagService>(),
            Substitute.For<IDatumTransformationCatalog>(),
            Options.Create(new CacheOptions()));

        var handler = new FeatureServerQueryHandler(deps, NullLogger<FeatureServerQueryHandler>.Instance);
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(Options.Create(new RbacOptions()))
            .AddSingleton(graphProvider)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };
        context.Request.Path = $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/generateRenderer";
        return (handler, context);
    }

    private static MetadataV2GraphSnapshot BuildLayerSnapshot()
    {
        var allowAnonymous = new AccessPolicy { AllowAnonymous = true };
        var fields = new[]
        {
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
            new MetadataV2Field { Name = "subcategory", Type = MetadataV2FieldType.String, Nullable = true },
            new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Double, Nullable = true },
            new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double, Nullable = true }
        };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-1", ServiceId, protocols: ["FeatureServer"], accessPolicy: allowAnonymous)
            .AddResource("res-1", "census", fields: fields, accessPolicy: allowAnonymous)
            .AddStorageBinding("bind-1", "res-1", "census", storageLayerId: 1)
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: LayerId)
            .Build();
        return new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow);
    }

    private static IResourceValidator CreateResourceValidator(MetadataV2GraphSnapshot snapshot)
    {
        var triple = new MetadataV2ServiceLayerTriple(
            snapshot.Graph.Services[0],
            snapshot.Graph.Publications[0],
            snapshot.Graph.Resources[0])
        { Snapshot = snapshot };
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceLayerV2Async(ServiceId, LayerId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple, snapshot));
        return validator;
    }

    private static IFilterExpressionService CreateNotNullFilterService()
    {
        var service = Substitute.For<IFilterExpressionService>();
        service.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                var expr = call.Arg<FilterExpression>();
                return FilterTranslationResult.Success(expr, new SqlFragment(FormatFilterSql(expr), []));
            });
        return service;
    }

    private static string FormatFilterSql(FilterExpression expression) => expression switch
    {
        UnaryExpression { Operator: UnaryOperator.IsNotNull, Operand: PropertyReference prop } => $"\"{prop.PropertyName}\" IS NOT NULL",
        BinaryExpression { Operator: BinaryOperator.And } bin => $"({FormatFilterSql(bin.Left)}) AND ({FormatFilterSql(bin.Right)})",
        _ => "1 = 1"
    };
}
