// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class FilterExpressionNormalizerTests
{
    [UnitTheory]
    [InlineData("12345678901234567890.1000")]
    [InlineData("-0.00")]
    public void Normalize_ExactDecimalLiteral_PreservesNumericPrecision(string text)
    {
        var expression = new BinaryExpression(new PropertyReference("amount"), BinaryOperator.Equal,
            new Literal(text, LiteralType.Text));
        var normalized = (BinaryExpression)FilterExpressionNormalizer.Normalize(expression,
            ResourceWithField("amount", MetadataV2FieldType.Decimal));
        ((Literal)normalized.Right).Value.Should().Be(decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
    }

    [UnitTheory]
    [InlineData("0.12345678901234567890123456789")]
    [InlineData("99999999999999999999999999999999")]
    public void Normalize_ExactDecimalLiteralBeyondPrecision_RejectsRounding(string text)
    {
        var expression = new BinaryExpression(new PropertyReference("amount"), BinaryOperator.Equal,
            new Literal(text, LiteralType.Text));
        FluentActions.Invoking(() => FilterExpressionNormalizer.Normalize(expression,
                ResourceWithField("amount", MetadataV2FieldType.Decimal)))
            .Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void Normalize_ExactDecimalBinaryFloat_RejectsPotentiallyRoundedInput()
    {
        var expression = new BinaryExpression(new PropertyReference("amount"), BinaryOperator.Equal,
            new Literal(0.1d, LiteralType.Number));
        FluentActions.Invoking(() => FilterExpressionNormalizer.Normalize(expression,
                ResourceWithField("amount", MetadataV2FieldType.Decimal)))
            .Should().Throw<ArgumentException>().WithMessage("*quoted decimal literal*");
    }

    [UnitTest]
    public void SRV_DB_007_StringFieldPreservesUntypedFesLiteralLexicalValue()
    {
        var expression = Fes20Parser.ParseFilter(
            "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo><fes:ValueReference>zip</fes:ValueReference><fes:Literal>02134</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>");

        var normalized = FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("zip", MetadataV2FieldType.String));

        var literal = normalized.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Text);
        literal.Value.Should().Be("02134");
    }

    [UnitTest]
    public void SRV_DB_017_TimeFieldCoercesTextLiteralToTimeOnly()
    {
        var expression = new BinaryExpression(
            new PropertyReference("open_time"), BinaryOperator.Equal,
            new Literal("08:00:00", LiteralType.Text));

        var normalized = FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("open_time", MetadataV2FieldType.Time));

        normalized.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Subject.Value.Should().Be(new TimeOnly(8, 0));
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Integer, "1000", 1000)]
    [InlineData(MetadataV2FieldType.BigInteger, "5000000000", 5000000000L)]
    [InlineData(MetadataV2FieldType.Float, "12.5", 12.5d)]
    [InlineData(MetadataV2FieldType.Double, "-3", -3)]
    public void SRV_DB_007_NumericFieldCoercesUntypedFesLiteral(MetadataV2FieldType type, string lexical, object expected)
    {
        var expression = Fes20Parser.ParseFilter(
            $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsGreaterThan><fes:ValueReference>pop</fes:ValueReference><fes:Literal>{lexical}</fes:Literal></fes:PropertyIsGreaterThan></fes:Filter>");

        var normalized = FilterExpressionNormalizer.Normalize(expression, ResourceWithField("pop", type));

        var literal = normalized.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Number);
        literal.Value.Should().Be(expected);
    }

    [UnitTest]
    public void SRV_DB_007_NumericFieldRejectsNonNumericText()
    {
        var expression = new BinaryExpression(
            new PropertyReference("pop"), BinaryOperator.Equal, new Literal("abc", LiteralType.Text));

        var act = () => FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("pop", MetadataV2FieldType.Integer));

        act.Should().Throw<ArgumentException>().WithMessage("*expects a numeric value*");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Uuid, "3F2504E0-4F89-11D3-9A0C-0305E82C3301", "\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"")]
    [InlineData(MetadataV2FieldType.Time, "08:00:00", "\"08:00:00\"")]
    public void SRV_DB_017_NormalizedUuidAndTimeLiteralsStillMatchInMemory(MetadataV2FieldType type, string lexical, string json)
    {
        var expression = new BinaryExpression(
            new PropertyReference("f"), BinaryOperator.Equal, new Literal(lexical, LiteralType.Text));

        var normalized = FilterExpressionNormalizer.Normalize(expression, ResourceWithField("f", type));

        using var document = System.Text.Json.JsonDocument.Parse(json);
        InMemoryFilterEvaluator.Evaluate(
            normalized,
            new Dictionary<string, System.Text.Json.JsonElement> { ["f"] = document.RootElement })
            .Should().BeTrue();
    }

    [UnitTest]
    public void Normalize_SourceObjectIdString_PreservesBusinessIdentifier()
    {
        var expression = new BinaryExpression(new PropertyReference("objectid"), BinaryOperator.Equal,
            new Literal("001899", LiteralType.Text));

        var normalized = FilterExpressionNormalizer.Normalize(expression,
            ResourceWithField("objectid", MetadataV2FieldType.String));

        var literal = normalized.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Text);
        literal.Value.Should().Be("001899");
    }

    [UnitTheory]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    [InlineData(0.0d, false)]
    [InlineData(1.0d, true)]
    public void Normalize_BooleanFieldNumericLiteral_UsesBooleanValue(object value, bool expected)
    {
        var expression = new BinaryExpression(new PropertyReference("enabled"), BinaryOperator.Equal,
            new Literal(value, LiteralType.Number));

        var normalized = (BinaryExpression)FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("enabled", MetadataV2FieldType.Boolean));

        var literal = normalized.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.Boolean);
        literal.Value.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(2L)]
    [InlineData(-1L)]
    [InlineData(0.5d)]
    public void Normalize_BooleanFieldOtherNumericLiteral_RejectsValue(object value)
    {
        var expression = new BinaryExpression(new PropertyReference("enabled"), BinaryOperator.Equal,
            new Literal(value, LiteralType.Number));

        var act = () => FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("enabled", MetadataV2FieldType.Boolean));

        act.Should().Throw<ArgumentException>().WithMessage("*expects a boolean value*");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.String)]
    [InlineData(MetadataV2FieldType.Integer)]
    [InlineData(MetadataV2FieldType.Boolean)]
    public void Normalize_TemporalPredicateOnNonTemporalField_RejectsAsClientError(MetadataV2FieldType type)
    {
        var expression = TemporalAfter2020("name");

        FluentActions.Invoking(() => FilterExpressionNormalizer.Normalize(expression, ResourceWithField("name", type)))
            .Should().Throw<ArgumentException>().WithMessage("Field 'name' is not a date or time field*");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.TimestampOffset)]
    [InlineData(MetadataV2FieldType.Date)]
    public void Normalize_TemporalPredicateOnTemporalField_IsAccepted(MetadataV2FieldType type)
    {
        var normalized = FilterExpressionNormalizer.Normalize(TemporalAfter2020("observed"),
            ResourceWithField("observed", type));

        normalized.Should().BeOfType<TemporalPredicate>();
    }

    [UnitTest]
    public void Normalize_TemporalPredicateBetweenStringAndTimestampFields_IsLeftToTheProvider()
    {
        var expression = new TemporalPredicate(TemporalOperator.Intersects,
            new PropertyReference("label"), new PropertyReference("observed"));
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "audit", Name = "Audit" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "observed", Type = MetadataV2FieldType.TimestampOffset }
            ]
        };

        FilterExpressionNormalizer.Normalize(expression, resource).Should().BeOfType<TemporalPredicate>();
    }

    private static TemporalPredicate TemporalAfter2020(string field) => new(
        TemporalOperator.Intersects,
        new PropertyReference(field),
        new IntervalLiteral(new Literal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime), null));

    private static MetadataV2Object ResourceWithField(string name, MetadataV2FieldType type)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "audit", Name = "Audit" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = name, Type = type }],
        };

    [UnitTest]
    public void EnumerateChildren_EachNodeShape_PreservesOrderAndRepeatedReferences()
    {
        var field = new PropertyReference("temperature");
        var first = new Literal(1, LiteralType.Number);
        var second = new Literal(2, LiteralType.Number);
        var geometry = new GeometryLiteral([], 4326, "WKT");
        var interval = new IntervalLiteral(first, second);
        FilterExpression[] arguments = [field, first, second, first];

        AssertChildren(field);
        AssertChildren(first);
        AssertChildren(geometry);
        AssertChildren(new UnaryExpression(UnaryOperator.IsNull, field), field);
        AssertChildren(new BinaryExpression(field, BinaryOperator.Equal, first), field, first);
        AssertChildren(new SpatialPredicate(SpatialOperator.Intersects, field, geometry), field, geometry);
        AssertChildren(new SpatialDistancePredicate(SpatialOperator.DWithin, field, geometry, first), field, geometry, first);
        AssertChildren(new TemporalPredicate(TemporalOperator.During, field, interval), field, interval);
        AssertChildren(new ArrayPredicate(ArrayOperator.Contains, field, first), field, first);
        AssertChildren(interval, first, second);
        AssertChildren(new IntervalLiteral(first, null), first);
        AssertChildren(new IntervalLiteral(null, second), second);
        AssertChildren(new IntervalLiteral(null, null));
        AssertChildren(new FunctionCall("NOW", []));
        AssertChildren(new FunctionCall("COALESCE", arguments), arguments);
        AssertChildren(new ArrayLiteral(arguments), arguments);
        AssertChildren(new ValueList(arguments), arguments);

        static void AssertChildren(FilterExpression node, params FilterExpression[] expected)
        {
            var index = 0;
            foreach (var child in FilterExpressionNormalizer.EnumerateChildren(node))
            {
                child.Should().BeSameAs(expected[index++]);
            }

            index.Should().Be(expected.Length);
        }
    }

    [UnitTest]
    public void EnumerateChildren_RepeatedFilterWalks_AvoidPerNodeAllocations()
    {
        var field = new PropertyReference("temperature");
        var values = new ValueList(Literals(4));
        FilterExpression[] nodes = [new BinaryExpression(field, BinaryOperator.In, values), field, values, .. values.Values];
        const int iterations = 512;

        CountChildren(nodes).Should().Be(6);
        var count = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            count += CountChildren(nodes);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        count.Should().Be(6 * iterations);
        // Allow incidental runtime overhead, while catching even one boxed enumerator per walk.
        allocated.Should().BeLessThan(1024L);

        static int CountChildren(FilterExpression[] nodes)
        {
            var count = 0;
            foreach (var node in nodes)
            {
                foreach (var child in FilterExpressionNormalizer.EnumerateChildren(node))
                {
                    if (child is not null)
                    {
                        count++;
                    }
                }
            }

            return count;
        }
    }

    [UnitTest]
    public void EnsureWithinBounds_NodeCountWithinCap_DoesNotThrow()
    {
        // One array node plus four elements.
        var expression = new ArrayLiteral(Literals(4));

        var act = () => FilterExpressionNormalizer.EnsureWithinBounds(expression, maxNodes: 5);

        act.Should().NotThrow();
    }

    [UnitTest]
    public void EnsureWithinBounds_WideNodeBeyondCap_StopsQueuingChildrenAtTheCap()
    {
        var elements = new CountingList(Literals(1_000));
        var expression = new ArrayLiteral(elements);

        var act = () => FilterExpressionNormalizer.EnsureWithinBounds(expression, maxNodes: 5);

        act.Should().Throw<ArgumentException>().WithMessage("*maximum size of 5 nodes*");
        elements.Enumerated.Should().Be(5);
    }

    private static FilterExpression[] Literals(int count)
        => Enumerable.Range(0, count)
            .Select(static i => (FilterExpression)new Literal(i, LiteralType.Number))
            .ToArray();

    private sealed class CountingList(IReadOnlyList<FilterExpression> inner) : IReadOnlyList<FilterExpression>
    {
        public int Enumerated { get; private set; }

        public int Count => inner.Count;

        public FilterExpression this[int index]
        {
            get
            {
                Enumerated++;
                return inner[index];
            }
        }

        public IEnumerator<FilterExpression> GetEnumerator()
        {
            foreach (var item in inner)
            {
                Enumerated++;
                yield return item;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [UnitTest]
    public void Normalize_DateTimeTextWithoutOffset_AssumesUtc()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-temporal", Name = "Temporal Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "event_time", Type = MetadataV2FieldType.DateTime },
            ],
        };

        var expression = new BinaryExpression(
            new PropertyReference("event_time"),
            BinaryOperator.Equal,
            new Literal("2024-02-16T10:00:00", LiteralType.Text));

        var normalized = FilterExpressionNormalizer.Normalize(expression, resource);

        var binary = normalized.Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;
        literal.Type.Should().Be(LiteralType.DateTime);

        var value = literal.Value.Should().BeOfType<DateTimeOffset>().Subject;
        value.Offset.Should().Be(TimeSpan.Zero);
        value.UtcDateTime.Should().Be(new DateTime(2024, 2, 16, 10, 0, 0, DateTimeKind.Utc));
    }

    [UnitTest]
    public void Normalize_GeodesicSpatialPredicate_PreservesGeodesicFlag()
    {
        // The OData parser marks geo.intersects predicates Geodesic; normalization
        // rebuilds the node and must not reset the protocol marker, otherwise the
        // SQL translator would silently fall back to planar semantics.
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-spatial", Name = "Spatial Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry },
            ],
        };

        var expression = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral([1, 2, 3, 4], 4326, "POINT(1 2)"))
        {
            Geodesic = true
        };

        var normalized = FilterExpressionNormalizer.Normalize(expression, resource);

        var spatial = normalized.Should().BeOfType<SpatialPredicate>().Subject;
        spatial.Geodesic.Should().BeTrue();
    }

    [UnitTest]
    public void Normalize_DeeplyNestedExpression_ThrowsArgumentException()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-nested", Name = "Nested Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "age", Type = MetadataV2FieldType.Integer },
            ],
        };

        FilterExpression expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("root", LiteralType.Text));

        for (var i = 0; i < FilterExpressionNormalizer.MaxExpressionDepth + 1; i++)
        {
            expression = new BinaryExpression(
                expression,
                BinaryOperator.And,
                new BinaryExpression(
                    new PropertyReference("age"),
                    BinaryOperator.GreaterThan,
                    new Literal(i, LiteralType.Number)));
        }

        var act = () => FilterExpressionNormalizer.Normalize(expression, resource);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {FilterExpressionNormalizer.MaxExpressionDepth}*");
    }

    [UnitTest]
    public void Normalize_DecimalBetweenWithQuotedAndIntegerBounds_Succeeds()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-decimal", Name = "Decimal Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal },
            ],
        };

        var expression = FilterExpressionHelpers.BuildBetweenExpression(
            new PropertyReference("amount"),
            new Literal("0.1", LiteralType.Text),
            new Literal(1, LiteralType.Number),
            negate: false);

        var normalized = FilterExpressionNormalizer.Normalize(expression, resource);

        var andExpr = normalized.Should().BeOfType<BinaryExpression>().Subject;
        var lower = andExpr.Left.Should().BeOfType<BinaryExpression>().Subject;
        var upper = andExpr.Right.Should().BeOfType<BinaryExpression>().Subject;
        lower.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(0.1m);
        upper.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(1);
    }

    [UnitTest]
    public void Normalize_BetweenWithIncompatiblePostCoercionBounds_ThrowsArgumentException()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-bounds", Name = "Bounds Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
        };

        var expression = FilterExpressionHelpers.BuildBetweenExpression(
            new PropertyReference("name"),
            new Literal("a", LiteralType.Text),
            new FunctionCall("LENGTH", [new Literal("b", LiteralType.Text)]),
            negate: false);

        var act = () => FilterExpressionNormalizer.Normalize(expression, resource);

        act.Should().Throw<ArgumentException>()
            .WithMessage("*Incompatible literal types*");
    }

    [UnitTheory]
    [InlineData("2024/01/01")]
    [InlineData("01/02/2024")]
    [InlineData("January 1, 2024")]
    [InlineData("2024-13-45")]
    public void Normalize_NonIsoDateTimeTextLiteral_ThrowsArgumentException(string value)
    {
        var expression = new BinaryExpression(
            new PropertyReference("event_date"),
            BinaryOperator.Equal,
            new Literal(value, LiteralType.Text));

        var act = () => FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("event_date", MetadataV2FieldType.DateTime));

        act.Should().Throw<ArgumentException>().WithMessage("*expects a datetime value*");
    }

    [UnitTheory]
    [InlineData("2024/01/01")]
    [InlineData("01/02/2024")]
    [InlineData("January 1, 2024")]
    [InlineData("2024-13-45")]
    public void Normalize_NonIsoDateTextLiteral_ThrowsArgumentException(string value)
    {
        var expression = new BinaryExpression(
            new PropertyReference("event_date"),
            BinaryOperator.Equal,
            new Literal(value, LiteralType.Text));

        var act = () => FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("event_date", MetadataV2FieldType.Date));

        act.Should().Throw<ArgumentException>().WithMessage("*expects a date value*");
    }

    [UnitTheory]
    [InlineData("2024-01-01")]
    [InlineData("2024-01-01T12:30:00Z")]
    [InlineData("2024-01-01 12:30:00Z")]
    [InlineData("2024-01-01T12:30:00+02:00")]
    [InlineData("2024-01-01T12:30:00.123456Z")]
    public void Normalize_ValidIsoDateTimeTextLiteral_Succeeds(string value)
    {
        var expression = new BinaryExpression(
            new PropertyReference("event_date"),
            BinaryOperator.Equal,
            new Literal(value, LiteralType.Text));

        var normalized = FilterExpressionNormalizer.Normalize(
            expression, ResourceWithField("event_date", MetadataV2FieldType.DateTime));

        normalized.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Subject.Type.Should().Be(LiteralType.DateTime);
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.Date)]
    [InlineData(MetadataV2FieldType.Boolean)]
    [InlineData(MetadataV2FieldType.Integer)]
    [InlineData(MetadataV2FieldType.BigInteger)]
    [InlineData(MetadataV2FieldType.Float)]
    [InlineData(MetadataV2FieldType.Double)]
    [InlineData(MetadataV2FieldType.TimestampOffset)]
    [InlineData(MetadataV2FieldType.Decimal)]
    [InlineData(MetadataV2FieldType.Uuid)]
    [InlineData(MetadataV2FieldType.Time)]
    [InlineData(MetadataV2FieldType.String)]
    public void Normalize_NullLiteralComparisonsAndInList_PreservesNull(MetadataV2FieldType fieldType)
    {
        var resource = ResourceWithField("target", fieldType);
        var nullLiteral = new Literal(null, LiteralType.Null);

        var equal = (BinaryExpression)FilterExpressionNormalizer.Normalize(
            new BinaryExpression(new PropertyReference("target"), BinaryOperator.Equal, nullLiteral),
            resource);
        var notEqual = (BinaryExpression)FilterExpressionNormalizer.Normalize(
            new BinaryExpression(new PropertyReference("target"), BinaryOperator.NotEqual, nullLiteral),
            resource);
        var inList = (BinaryExpression)FilterExpressionNormalizer.Normalize(
            new BinaryExpression(new PropertyReference("target"), BinaryOperator.In, new ValueList([nullLiteral])),
            resource);

        equal.Right.Should().BeOfType<Literal>().Which.Type.Should().Be(LiteralType.Null);
        notEqual.Right.Should().BeOfType<Literal>().Which.Type.Should().Be(LiteralType.Null);
        inList.Right.Should().BeOfType<ValueList>().Which.Values
            .Should().ContainSingle().Which.Should().BeOfType<Literal>().Which.Type.Should().Be(LiteralType.Null);
    }

    [UnitTest]
    public void Normalize_NullLiteralOnUnknownField_StillThrowsUnknownFilterFieldException()
    {
        var expression = new BinaryExpression(
            new PropertyReference("missing"),
            BinaryOperator.Equal,
            new Literal(null, LiteralType.Null));

        var act = () => FilterExpressionNormalizer.Normalize(expression, ResourceWithField("known", MetadataV2FieldType.Integer));

        act.Should().Throw<UnknownFilterFieldException>().Which.PropertyName.Should().Be("missing");
    }
}
