// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Queries.Filters.GeoServicesSql;

public sealed class GeoServicesSqlRc3ParityTests
{
    private readonly GeoServicesSqlParser _parser = new();

    [UnitTest]
    public void FilterFieldSchema_OrdinaryColumnsNamedShapeAndObjectId_UseDeclaredTypes()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "fid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "object_id", Type = MetadataV2FieldType.String });
        var schema = FilterFieldSchema.From(resource);

        schema.TryGetFieldType("shape", out var shapeType).Should().BeTrue();
        schema.TryGetFieldType("object_id", out var objectIdType).Should().BeTrue();
        shapeType.Should().Be(MetadataV2FieldType.String);
        objectIdType.Should().Be(MetadataV2FieldType.String);
    }

    [UnitTheory]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '2-3' YEAR TO MONTH", "YEAR", "MONTH")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02' DAY TO HOUR", "DAY", "HOUR")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02:03' DAY TO MINUTE", "DAY", "MINUTE")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02:03:04' DAY TO SECOND", "DAY", "SECOND")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '02:03' HOUR TO MINUTE", "HOUR", "MINUTE")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '02:03:04' HOUR TO SECOND", "HOUR", "SECOND")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '03:04' MINUTE TO SECOND", "MINUTE", "SECOND")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1 02:03:04.5' DAY(3) TO SECOND(2)", "DAY", "SECOND")]
    public void Parse_IntervalWithRangeQualifier_ProducesThreeArgIntervalCall(
        string whereClause,
        string expectedStart,
        string expectedEnd)
    {
        var expression = _parser.Parse(whereClause);

        var comparison = expression.Should().BeOfType<BinaryExpression>().Subject;
        var add = comparison.Right.Should().BeOfType<BinaryExpression>().Subject;
        var interval = add.Right.Should().BeOfType<FunctionCall>().Subject;
        interval.FunctionName.Should().Be("INTERVAL");
        interval.Arguments.Should().HaveCount(3);
        interval.Arguments[1].Should().BeOfType<Literal>().Which.Value.Should().Be(expectedStart);
        interval.Arguments[2].Should().BeOfType<Literal>().Which.Value.Should().Be(expectedEnd);
    }

    [UnitTheory]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1' YEAR TO DAY")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL '1' SECOND TO DAY")]
    [InlineData("created_at > TIMESTAMP '2025-01-01 00:00:00' + INTERVAL 1 DAY TO SECOND")]
    public void Parse_InvalidIntervalRangeQualifier_ThrowsArgumentException(string whereClause)
    {
        var act = () => _parser.Parse(whereClause);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [InlineData("CHAR_LENGTH(name) = 5", "CHAR_LENGTH")]
    [InlineData("CHARACTER_LENGTH(name) >= 3", "CHARACTER_LENGTH")]
    public void Parse_CharLengthFunctions_AreAccepted(string whereClause, string expectedName)
    {
        var expression = _parser.Parse(whereClause);

        var binary = expression.Should().BeOfType<BinaryExpression>().Subject;
        binary.Left.Should().BeOfType<FunctionCall>().Which.FunctionName.Should().Be(expectedName);
    }

    [UnitTest]
    public void Parse_TimeLiteralAndTimeColumn_AreBothSupported()
    {
        var literalExpr = _parser.Parse("open_time >= time '09:30:15' AND time = TIME '17:45:00.25'");

        var andExpr = literalExpr.Should().BeOfType<BinaryExpression>().Subject;
        var left = andExpr.Left.Should().BeOfType<BinaryExpression>().Subject;
        var right = andExpr.Right.Should().BeOfType<BinaryExpression>().Subject;
        left.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(new TimeOnly(9, 30, 15));
        right.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("time");
        right.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(new TimeOnly(17, 45, 0, 250));
    }

    [UnitTest]
    public void Parse_NationalStringLiteral_ParsesAsTextLiteral()
    {
        var expression = _parser.Parse("name = N'Tokyo' OR name = n'O''Brien'");

        var orExpr = expression.Should().BeOfType<BinaryExpression>().Subject;
        orExpr.Left.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Which.Value.Should().Be("Tokyo");
        orExpr.Right.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Which.Value.Should().Be("O'Brien");
    }

    [UnitTest]
    public void Normalize_UnquotedDecimalsInWhere_PreserveExactDecimalValues()
    {
        var resource = CreateResource(new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal });
        var expression = _parser.Parse("amount = 12.34 AND amount >= -5.25 AND amount IN (.5, -0.75)");

        var normalized = FilterExpressionNormalizer.Normalize(expression, resource);

        var topAnd = normalized.Should().BeOfType<BinaryExpression>().Subject;
        var leftAnd = topAnd.Left.Should().BeOfType<BinaryExpression>().Subject;
        leftAnd.Left.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Which.Value.Should().Be(12.34m);
        leftAnd.Right.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<Literal>().Which.Value.Should().Be(-5.25m);
        var inList = topAnd.Right.Should().BeOfType<BinaryExpression>().Subject.Right
            .Should().BeOfType<ValueList>().Subject;
        inList.Values.Select(static node => ((Literal)node).Value).Should().Equal(0.5m, -0.75m);
    }

    [UnitTest]
    public void LimitsOptionsAndQueryProcessor_RaisedMaxOffset_AllowsConfiguredOffset()
    {
        var options = new LimitsOptions { Query = new QueryLimits { MaxOffset = 2_500_000 } };
        var validation = new LimitsOptionsValidator().Validate(null, options);
        validation.Succeeded.Should().BeTrue();

        var processor = new QueryProcessor(
            Substitute.For<IFilterExpressionTranslator>(),
            Substitute.For<IFeatureReader>(),
            NullLogger<QueryProcessor>.Instance);
        var resource = CreateResource(new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String });
        var hints = QueryHints.Create() with { MaxOffset = options.Query.MaxOffset };

        processor.ValidateQuery(new UnifiedQuery { Offset = 2_000_000, Hints = hints }, resource).IsValid.Should().BeTrue();
        processor.ValidateQuery(new UnifiedQuery { Offset = 2_500_001, Hints = hints }, resource).IsValid.Should().BeFalse();
    }

    private static MetadataV2Object CreateResource(params MetadataV2Field[] fields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields
        };
}
