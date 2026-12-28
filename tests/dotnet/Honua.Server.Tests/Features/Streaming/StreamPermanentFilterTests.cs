// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

[Protocol(TestProtocols.Streaming)]
public sealed class StreamPermanentFilterTests
{
    [UnitTest]
    public void AppendPermanentFilterPredicate_ComparableFilter_AddsPredicate()
    {
        var predicates = new List<FilterExpression>();

        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification <> 'secret'"))],
            Filters(),
            predicates);

        act.Should().NotThrow();
        predicates.Should().ContainSingle();
        var security = new StreamSubscriberSecurity(
            new HashSet<string>(StringComparer.Ordinal) { "svc" },
            new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>
            {
                [("svc", 1)] = new StreamLayerReadPolicy(predicates, new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            },
            new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>());
        security.Allows(Envelope("public")).Should().BeTrue();
        security.Allows(Envelope("secret")).Should().BeFalse();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_UnsupportedLanguage_Throws()
    {
        var predicates = new List<FilterExpression>();

        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification <> 'secret'", "not-a-language"))],
            Filters(),
            predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_ExcessiveDepth_Throws()
    {
        var predicates = new List<FilterExpression>();
        var expression = string.Join(
            " AND ",
            Enumerable.Repeat("classification <> 'a'", InMemoryFilterEvaluator.MaxStreamingDepth + 2));

        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression))],
            Filters(),
            predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_NoSavedFilter_LeavesPredicatesUntouched()
    {
        var predicates = new List<FilterExpression>();

        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(null))],
            Filters(),
            predicates);

        act.Should().NotThrow();
        predicates.Should().BeEmpty();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_DifferentFieldCasing_UsesCanonicalName()
    {
        var predicates = new List<FilterExpression>();
        FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("CLASSIFICATION IS NULL"))], Filters(), predicates);

        var predicate = predicates.Should().ContainSingle().Subject;
        var expression = predicate.Should().BeOfType<UnaryExpression>().Subject;
        expression.Operand.Should().Be(new PropertyReference("classification"));
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("secret").Attributes!).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.BigInteger, "classification IN (1, 9007199254740993)", "9007199254740993")]
    [InlineData(MetadataV2FieldType.BigInteger, "classification = -1", "-1")]
    [InlineData(MetadataV2FieldType.BigInteger, "classification IN (-1, -9223372036854775808)", "-9223372036854775808")]
    [InlineData(MetadataV2FieldType.Integer, "classification = -2147483648", "-2147483648")]
    [InlineData(MetadataV2FieldType.Boolean, "classification = TRUE", "true")]
    public void AppendPermanentFilterPredicate_ComparableScalar_EvaluatesConsistently(
        MetadataV2FieldType fieldType, string expression, string jsonValue)
    {
        var predicates = new List<FilterExpression>();
        FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression, fieldType: fieldType))], Filters(), predicates);
        var attributes = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
        {
            ["classification"] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(jsonValue)
        };

        InMemoryFilterEvaluator.Evaluate(predicates.Should().ContainSingle().Subject, attributes).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.Date)]
    [InlineData(MetadataV2FieldType.Time)]
    public void AppendPermanentFilterPredicate_TemporalField_Throws(MetadataV2FieldType fieldType)
    {
        var resource = Resource("classification IS NULL", fieldType: fieldType);
        var predicates = new List<FilterExpression>();

        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate([new(resource)], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("classification NOT IN (9007199254740992, 0.5)")]
    [InlineData("classification <> 0.5")]
    [InlineData("classification <> -0.5")]
    public void AppendPermanentFilterPredicate_FloatingLiteral_Throws(string expression)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression, fieldType: MetadataV2FieldType.BigInteger))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("classification < 'Ａ'")]
    [InlineData("classification <= 'a'")]
    [InlineData("classification > 'a'")]
    [InlineData("classification >= 'a'")]
    public void AppendPermanentFilterPredicate_OrderingComparison_Throws(string expression)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("classification = 1", "1")]
    [InlineData("classification <> TRUE", "True")]
    public void AppendPermanentFilterPredicate_NormalizedStringLiteral_PreservesText(string expression, string value)
    {
        var predicates = new List<FilterExpression>();
        FeatureStreamEndpoints.AppendPermanentFilterPredicate([new(Resource(expression))], Filters(), predicates);

        var predicate = predicates.Should().ContainSingle().Subject.Should().BeOfType<BinaryExpression>().Subject;
        predicate.Right.Should().Be(new Literal(value, LiteralType.Text));
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope(value).Attributes!).Should()
            .Be(predicate.Operator == BinaryOperator.Equal);
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("other").Attributes!).Should()
            .Be(predicate.Operator == BinaryOperator.NotEqual);
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_MixedOperandTypes_Throws()
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification NOT IN ('a', 1)", fieldType: MetadataV2FieldType.Integer))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Double)]
    [InlineData(MetadataV2FieldType.Float)]
    public void AppendPermanentFilterPredicate_FloatingPointField_Throws(MetadataV2FieldType fieldType)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification <> 9007199254740993", fieldType: fieldType))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("classification LIKE 'secret%'")]
    [InlineData("classification NOT LIKE 'secret%'")]
    [InlineData("NOT (classification LIKE 'secret%')")]
    public void AppendPermanentFilterPredicate_PatternComparison_Throws(string expression)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("classification <> 'AABBCCDD-1122-3344-5566-778899AABBCC'")]
    [InlineData("classification IS NULL")]
    public void AppendPermanentFilterPredicate_UuidField_Throws(string expression)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource(expression, fieldType: MetadataV2FieldType.Uuid))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_SeveralLayersOfOneDataset_AcceptsARowThatAnyOfThemShows()
    {
        var predicates = new List<FilterExpression>();

        FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification = 'public'")), new(Resource("classification = 'internal'"))], Filters(), predicates);

        var predicate = predicates.Should().ContainSingle().Subject;
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("public").Attributes!).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("internal").Attributes!).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("secret").Attributes!).Should().BeFalse();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_ManyFilteredLayers_UsesBalancedOrWithinDepthLimit()
    {
        var predicates = new List<FilterExpression>();
        var targets = Enumerable.Range(0, 20)
            .Select(index => new Honua.Core.Features.FeatureStore.Services.LayerReadSecurityTarget(
                Resource($"classification = 'group-{index}'")))
            .ToArray();

        FeatureStreamEndpoints.AppendPermanentFilterPredicate(targets, Filters(), predicates);

        var predicate = predicates.Should().ContainSingle().Subject;
        InMemoryFilterEvaluator.ExceedsMaxDepth(predicate).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("group-0").Attributes!).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("group-19").Attributes!).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(predicate, Envelope("other").Attributes!).Should().BeFalse();
    }

    [UnitTest]
    public async Task ResolveSingleLayerPolicyAsync_ManyFilteredLayers_StreamsMatchingRows()
    {
        var fields = StringFields("classification", "zone");
        var targets = Enumerable.Range(0, 24)
            .Select(index => FilteredTarget("roads", fields, $"classification = 'group-{index}' AND zone = 'north'"))
            .ToArray();

        var security = await ResolvePolicySecurityAsync(targets);

        security.HasRowPredicates.Should().BeTrue();
        security.Allows(EnvelopeWith(("classification", "group-23"), ("zone", "north"))).Should().BeTrue();
        security.Allows(EnvelopeWith(("classification", "group-23"), ("zone", "south"))).Should().BeFalse();
    }

    [UnitTest]
    public async Task ResolveSingleLayerPolicyAsync_TwoLayersFilteringDifferentFields_AllowsRowMissingOtherLayersField()
    {
        var fields = StringFields("status", "category");
        var targets = new[]
        {
            FilteredTarget("incidents", fields, "status = 'open'"),
            FilteredTarget("incidents", fields, "category = 'fire'")
        };

        var security = await ResolvePolicySecurityAsync(targets);

        security.Allows(EnvelopeWith(("status", "open"))).Should().BeTrue();
        security.Allows(EnvelopeWith(("category", "fire"))).Should().BeTrue();
        security.Allows(EnvelopeWith(("status", "closed"))).Should().BeFalse();
    }

    private static MetadataV2Field[] StringFields(params string[] names)
        => names.Select(static name => new MetadataV2Field { Name = name, Type = MetadataV2FieldType.String }).ToArray();

    private static Honua.Core.Features.FeatureStore.Services.LayerReadSecurityTarget FilteredTarget(
        string id, MetadataV2Field[] fields, string expression)
        => new(new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
            SchemaFields = fields,
            PermanentFilter = new MetadataV2PermanentFilter
            {
                Expression = expression,
                Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
            }
        });

    private static async Task<StreamSubscriberSecurity> ResolvePolicySecurityAsync(
        Honua.Core.Features.FeatureStore.Services.LayerReadSecurityTarget[] targets)
    {
        var rowSource = Substitute.For<Honua.Core.Features.Authorization.Abstractions.IRowLevelSecurityFilterSource>();
        rowSource.ResolveExpressionsAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<FilterExpression>());
        var fieldSource = Substitute.For<Honua.Core.Features.Authorization.Abstractions.IFieldMaskSource>();
        fieldSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(System.Collections.Immutable.ImmutableArray<string>.Empty);

        var (policy, unstreamable) = await FeatureStreamEndpoints.ResolveSingleLayerPolicyAsync(
            targets, (rowSource, fieldSource, Filters()), CancellationToken.None);

        unstreamable.Should().BeFalse();
        policy.Should().NotBeNull();
        return new StreamSubscriberSecurity(
            new HashSet<string>(StringComparer.Ordinal) { "svc" },
            new Dictionary<(string Service, int Layer), StreamLayerReadPolicy> { [("svc", 1)] = policy! },
            new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>());
    }

    private static FeatureStreamEnvelope EnvelopeWith(params (string Name, string Value)[] pairs)
        => Envelope("ignored") with
        {
            Attributes = pairs.ToDictionary(
                static pair => pair.Name,
                static pair => System.Text.Json.JsonSerializer.SerializeToElement(pair.Value),
                StringComparer.Ordinal)
        };

    [UnitTest]
    public void AppendPermanentFilterPredicate_OneOfTheLayersHasNoFilter_AddsNoPredicate()
    {
        var predicates = new List<FilterExpression>();

        FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("classification = 'public'")), new(Resource(null))], Filters(), predicates);

        predicates.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("OBJECTID")]
    [InlineData("object_id")]
    [InlineData("id")]
    [InlineData("LAYERID")]
    [InlineData("layer_id")]
    [InlineData("geom")]
    [InlineData("GEOMETRY")]
    [InlineData("shape")]
    public void AppendPermanentFilterPredicate_SystemField_Throws(string fieldName)
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource($"{fieldName} IS NULL", new MetadataV2Field { Name = fieldName, Type = MetadataV2FieldType.Integer }))],
            Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    [UnitTest]
    public void AppendPermanentFilterPredicate_UnknownField_Throws()
    {
        var predicates = new List<FilterExpression>();
        var act = () => FeatureStreamEndpoints.AppendPermanentFilterPredicate(
            [new(Resource("missing_field IS NULL"))], Filters(), predicates);

        act.Should().Throw<InvalidOperationException>();
        predicates.Should().BeEmpty();
    }

    private static FilterExpressionService Filters()
        => new FilterExpressionService(new FilterExpressionTranslator(Substitute.For<ISqlFilterTranslator>()));

    private static MetadataV2Object Resource(
        string? expression,
        string? language = null,
        MetadataV2FieldType fieldType = MetadataV2FieldType.String)
        => Resource(expression, new MetadataV2Field { Name = "classification", Type = fieldType }, language);

    private static MetadataV2Object Resource(
        string? expression,
        MetadataV2Field field,
        string? language = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "roads", Name = "roads" },
            SchemaFields =
            [
                field
            ],
            PermanentFilter = expression is null
                ? null
                : new MetadataV2PermanentFilter
                {
                    Expression = expression,
                    Language = language ?? MetadataV2PermanentFilterLanguages.GeoServicesSql
                }
        };

    private static FeatureStreamEnvelope Envelope(string classification)
        => new()
        {
            EventId = "event",
            Cursor = 1,
            Timestamp = DateTimeOffset.UnixEpoch,
            Protocol = "rest",
            RequestId = "request",
            ServiceId = "svc",
            LayerId = 1,
            ObjectId = 10,
            FeatureId = "10",
            Operation = "update",
            Attributes = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
            {
                ["classification"] = System.Text.Json.JsonSerializer.SerializeToElement(classification)
            }
        };
}
