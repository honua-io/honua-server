// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Filtering;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoServicesWithheldFieldsTests
{
    private static readonly MetadataV2Object Resource = new()
    {
        SchemaFields =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new() { Name = "status", Type = MetadataV2FieldType.Integer },
            new() { Name = "salary", Type = MetadataV2FieldType.Double, Hidden = true },
        ]
    };

    [Theory]
    [InlineData("""{"renderer":{"type":"uniqueValue","field1":"SALARY"}}""")]
    [InlineData("""{"renderer":{"type":"classBreaks","field":"status","normalizationField":"salary"}}""")]
    [InlineData("""{"renderer":{"visualVariables":[{"type":"sizeInfo","field":"salary"}]}}""")]
    [InlineData("""{"renderer":{"valueExpression":"$feature.salary > 10"}}""")]
    [InlineData("""{"renderer":{"valueExpression":"$feature['salary']"}}""")]
    [InlineData("""{"title":"Pay {salary}","fieldInfos":[]}""")]
    [InlineData("""{"mediaInfos":[{"type":"barchart","value":{"fields":["salary"]}}]}""")]
    [InlineData("""{"renderer":{"valueExpression":"DomainName($feature, 'salary')"}}""")]
    public void WithoutWithheldReferences_DocumentNamingWithheldField_IsDropped(string json)
    {
        GeoServicesWithheldFields.WithoutWithheldReferences(Parse(json), Resource).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"renderer":{"type":"uniqueValue","field1":"status","uniqueValueInfos":[{"label":"salary band"}]}}""")]
    [InlineData("""{"title":"{status}","labelingInfo":[{"labelExpression":"[status]"}]}""")]
    public void WithoutWithheldReferences_DocumentNamingOnlyVisibleFields_IsKept(string json)
    {
        GeoServicesWithheldFields.WithoutWithheldReferences(Parse(json), Resource).Should().NotBeNull();
    }

    [Fact]
    public void WithoutWithheldReferences_PopupFieldEntryOfWithheldField_IsRemovedAndPopupKept()
    {
        var popup = Parse("""{"title":"{status}","fieldInfos":[{"fieldName":"status"},{"fieldName":"salary","visible":false}]}""");

        var kept = GeoServicesWithheldFields.WithoutWithheldReferences(popup, Resource);

        kept!.Value.GetProperty("fieldInfos").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("fieldName").GetString().Should().Be("status");
    }

    [Theory]
    [InlineData("""{"labelExpression":"[salary]"}""")]
    [InlineData("""{"labelExpression":"[status]","where":"salary > 100000"}""")]
    public void WithoutWithheldReferences_LabelClassNamingWithheldField_IsRemovedAndRendererKept(string labelClass)
    {
        var drawingInfo = Parse($$"""{"renderer":{"type":"simple"},"labelingInfo":[{{labelClass}}]}""");

        var kept = GeoServicesWithheldFields.WithoutWithheldReferences(drawingInfo, Resource);

        kept!.Value.GetProperty("labelingInfo").GetArrayLength().Should().Be(0);
        kept.Value.GetProperty("renderer").GetProperty("type").GetString().Should().Be("simple");
    }

    [Fact]
    public void ResolveEditFieldsInfo_EveryEditorTrackingFieldWithheld_ReturnsNull()
    {
        var resource = Resource with { Editing = new MetadataV2ObjectEditing { CreatorField = "salary" } };

        FeatureServerEndpoints.ResolveEditFieldsInfo(resource).Should().BeNull();
    }

    [Fact]
    public void WithoutWithheldTimeFields_TimeExtentOverWithheldField_IsOmitted()
    {
        var timeInfo = new FeatureServerTimeInfo { StartTimeField = "salary" };

        GeoServicesWithheldFields.WithoutWithheldTimeFields(Resource, timeInfo).Should().BeNull();
    }

    [Fact]
    public void ResolveEditFieldsInfo_WithheldEditorTrackingField_IsNotNamed()
    {
        var resource = Resource with { Editing = new MetadataV2ObjectEditing { CreatorField = "salary", EditorField = "status" } };

        var info = FeatureServerEndpoints.ResolveEditFieldsInfo(resource);

        info!.CreatorField.Should().BeNull();
        info.EditorField.Should().Be("status");
    }

    [Fact]
    public void ResolveVisibleSubtypes_SubtypeFieldWithheld_ReturnsNull()
    {
        var resource = Resource with { Subtypes = new MetadataV2Subtypes { SubtypeField = "salary" } };

        FeatureServerEndpoints.ResolveVisibleSubtypes(resource).Should().BeNull();
    }

    [Fact]
    public void ResolveVisibleSubtypes_OverrideOfWithheldField_IsRemoved()
    {
        var overrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
        {
            ["salary"] = new() { DefaultValue = JsonSerializer.SerializeToElement(90000) },
            ["objectid"] = new(),
        };
        var resource = Resource with
        {
            Subtypes = new MetadataV2Subtypes { SubtypeField = "status", Subtypes = [new() { Name = "A", FieldOverrides = overrides }] }
        };

        var subtype = FeatureServerEndpoints.ResolveVisibleSubtypes(resource)!.Subtypes.Should().ContainSingle().Subject;

        subtype.FieldOverrides.Keys.Should().BeEquivalentTo(["objectid"]);
    }

    [UnitTest]
    public void Translate_LayerDefNamingHiddenField_IsRejected()
    {
        var filterService = new SchemaValidatingFilterService();

        var result = GeoServicesWhereClause.Translate(filterService, Resource, "salary = 1");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("salary");
    }

    [UnitTest]
    public void Translate_LayerDefNamingVisibleField_Succeeds()
    {
        var filterService = new SchemaValidatingFilterService();

        var result = GeoServicesWhereClause.Translate(filterService, Resource, "status = 1");

        result.IsSuccess.Should().BeTrue();
        result.SqlFilter.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("name LIKE '%50!%%' ESCAPE '!'")]
    [InlineData("name NOT LIKE '%50!%%' ESCAPE '!'")]
    [InlineData("STARTSWITH(name, 'A')")]
    [InlineData("NOT CONTAINS(name, 'A')")]
    [InlineData("is_active")]
    [InlineData("NOT is_active")]
    [InlineData("status = 1")]
    [InlineData("COALESCE(is_active, FALSE)")]
    [InlineData("NULLIF(is_active, status = 1)")]
    [InlineData("IIF(status = 1, is_active, NULL)")]
    [InlineData("CASE WHEN status = 1 THEN is_active ELSE FALSE END")]
    [InlineData("CASE status WHEN 1 THEN TRUE END")]
    [InlineData("COALESCE(status, 0) = 1 AND is_active")]
    public void TranslateCallerWhere_BooleanPredicate_IsTranslated(string where)
    {
        var (sqlFilter, error) = TranslateWithGeoServicesParser(where);

        error.Should().BeNull();
        sqlFilter.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("status")]
    [InlineData("NOT status")]
    [InlineData("UPPER(name)")]
    [InlineData("status + 1")]
    [InlineData("status = 1 AND status")]
    [InlineData("is_active OR status")]
    [InlineData("COALESCE(status, 0)")]
    [InlineData("COALESCE(is_active, 'x')")]
    [InlineData("COALESCE(NULL, NULL)")]
    [InlineData("NULLIF(status, 1)")]
    [InlineData("IIF(status = 1, name, 'x')")]
    [InlineData("IIF(status, TRUE, FALSE)")]
    [InlineData("CASE WHEN status = 1 THEN 1 END")]
    [InlineData("CASE WHEN status = 1 THEN TRUE ELSE 0 END")]
    [InlineData("NOT CASE WHEN status = 1 THEN 1 END")]
    [InlineData("status = 1 AND COALESCE(status, 0)")]
    public void TranslateCallerWhere_NonBooleanExpression_ReturnsBadRequest(string where)
    {
        var (sqlFilter, error) = TranslateWithGeoServicesParser(where);

        sqlFilter.Should().BeNull();
        error.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static (SqlFragment? SqlFilter, IResult? Error) TranslateWithGeoServicesParser(string where)
    {
        var translator = Substitute.For<IFilterExpressionTranslator>();
        translator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>()).Returns(new SqlFragment("1 = 1", []));
        using var services = new ServiceCollection()
            .AddSingleton<IFilterExpressionService>(new FilterExpressionService(translator))
            .BuildServiceProvider();
        var resource = Resource with
        {
            SchemaFields =
            [
                .. Resource.SchemaFields,
                new() { Name = "name", Type = MetadataV2FieldType.String },
                new() { Name = "is_active", Type = MetadataV2FieldType.Boolean },
            ]
        };

        return FeatureServerEndpoints.TranslateCallerWhere(new DefaultHttpContext { RequestServices = services }, resource, where);
    }

    [UnitTest]
    public void TranslateCallerWhere_HiddenField_ReturnsBadRequest()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IFilterExpressionService>(new SchemaValidatingFilterService())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var (sqlFilter, error) = FeatureServerEndpoints.TranslateCallerWhere(context, Resource, "salary = 1");

        sqlFilter.Should().BeNull();
        error.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public void TranslateCallerWhere_BlankWhere_ReturnsNoFilter()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var (sqlFilter, error) = FeatureServerEndpoints.TranslateCallerWhere(context, Resource, "   ");

        sqlFilter.Should().BeNull();
        error.Should().BeNull();
    }

    [UnitTest]
    public void TranslateCallerWhere_NullExpression_ReturnsNoFilter()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IFilterExpressionService>(new NullExpressionFilterService())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var (sqlFilter, error) = FeatureServerEndpoints.TranslateCallerWhere(context, Resource, "1=1");

        sqlFilter.Should().BeNull();
        error.Should().BeNull();
    }

    [UnitTest]
    public void TranslateCallerWhere_ParseFailureWithoutMessage_ReturnsBadRequest()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IFilterExpressionService>(new NullMessageFailureFilterService())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var (sqlFilter, error) = FeatureServerEndpoints.TranslateCallerWhere(context, Resource, "bad");

        sqlFilter.Should().BeNull();
        error.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public void TryBuildLayerSqlFilter_WhereNamingHiddenField_IsRejected()
    {
        var filterService = new SchemaValidatingFilterService();

        var ok = MapServerEndpoints.TryBuildLayerSqlFilter(
            filterService,
            Resource,
            where: "salary = 1",
            time: null,
            timeRelation: null,
            out var sqlFilter,
            out var error);

        ok.Should().BeFalse();
        sqlFilter.Should().BeNull();
        error.Should().Contain("salary");
    }

    [UnitTest]
    public void TryBuildLayerSqlFilter_WhereIsNotACondition_IsRejected()
    {
        var ok = MapServerEndpoints.TryBuildLayerSqlFilter(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Resource,
            where: "status = 1 AND status",
            time: null,
            timeRelation: null,
            out _,
            out var error);

        ok.Should().BeFalse();
        error.Should().Be("Invalid where clause.");
    }

    [UnitTest]
    public void TryBuildLayerSqlFilter_VisibleWhereWithHiddenTemporalField_AllowsServerTemporalPredicate()
    {
        var temporalResource = Resource with
        {
            SchemaFields =
            [
                .. Resource.SchemaFields,
                new() { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Hidden = true }
            ],
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "observed_at" }
        };
        var filterService = new SchemaValidatingFilterService();

        var ok = MapServerEndpoints.TryBuildLayerSqlFilter(
            filterService,
            temporalResource,
            where: "status = 1",
            time: "1704067200000,1704153600000",
            timeRelation: null,
            out var sqlFilter,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        sqlFilter.Should().NotBeNull();
    }

    [UnitTest]
    public void TryBuildLayerSqlFilter_HiddenWhereWithTemporalField_IsRejected()
    {
        var temporalResource = Resource with
        {
            SchemaFields =
            [
                .. Resource.SchemaFields,
                new() { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Hidden = true }
            ],
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "observed_at" }
        };
        var filterService = new SchemaValidatingFilterService();

        var ok = MapServerEndpoints.TryBuildLayerSqlFilter(
            filterService,
            temporalResource,
            where: "salary = 1",
            time: "1704067200000,1704153600000",
            timeRelation: null,
            out var sqlFilter,
            out var error);

        ok.Should().BeFalse();
        sqlFilter.Should().BeNull();
        error.Should().Contain("salary");
    }

    private static JsonElement Parse(string json) => JsonElement.Parse(json);

    private sealed class SchemaValidatingFilterService : IFilterExpressionService
    {
        public FilterParseResult Parse(FilterLanguage language, string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                return FilterParseResult.Success(null);
            }

            var parts = filter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
            {
                return FilterParseResult.Failure("Invalid filter syntax.");
            }

            return FilterParseResult.Success(new BinaryExpression(
                new PropertyReference(parts[0]),
                BinaryOperator.Equal,
                new Literal(1, LiteralType.Number)));
        }

        public FilterParseResult ParseAndNormalize(FilterLanguage language, string? filter, MetadataV2Object resource)
            => Parse(language, filter);

        public FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource) => expression;

        public FilterTranslationResult Translate(FilterExpression? expression, MetadataV2Object resource)
        {
            if (expression is null)
            {
                return FilterTranslationResult.Success(null, null);
            }

            var declared = resource.SchemaFields
                .Select(static field => field.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var field in FeatureQuerySecurity.CollectFieldReferences(expression))
            {
                if (!declared.Contains(field))
                {
                    return FilterTranslationResult.Failure($"Field '{field}' does not exist.", isUnknownField: true);
                }
            }

            return FilterTranslationResult.Success(expression, new SqlFragment("1 = 1", []));
        }
    }

    private sealed class NullExpressionFilterService : IFilterExpressionService
    {
        public FilterParseResult Parse(FilterLanguage language, string? filter)
            => FilterParseResult.Success(null);

        public FilterParseResult ParseAndNormalize(FilterLanguage language, string? filter, MetadataV2Object resource)
            => Parse(language, filter);

        public FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource) => expression;

        public FilterTranslationResult Translate(FilterExpression? expression, MetadataV2Object resource)
            => FilterTranslationResult.Success(null, null);
    }

    private sealed class NullMessageFailureFilterService : IFilterExpressionService
    {
        public FilterParseResult Parse(FilterLanguage language, string? filter)
            => FilterParseResult.Failure(null!);

        public FilterParseResult ParseAndNormalize(FilterLanguage language, string? filter, MetadataV2Object resource)
            => Parse(language, filter);

        public FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource) => expression;

        public FilterTranslationResult Translate(FilterExpression? expression, MetadataV2Object resource)
            => FilterTranslationResult.Success(null, null);
    }
}
