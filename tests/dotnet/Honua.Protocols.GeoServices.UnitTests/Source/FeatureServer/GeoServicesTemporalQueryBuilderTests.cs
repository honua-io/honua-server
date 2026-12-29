// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
public sealed class GeoServicesTemporalQueryBuilderTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_NonTimeEnabledLayer_RejectsTimeWithArgumentException()
    {
        // Per honua's documented temporal-animation contract, a non-empty time=
        // filter against a non-time-enabled layer is rejected with an ArgumentException
        // (mapped to HTTP 400) rather than silently ignored.
        var resource = BuildNonTemporalResource();
        var time = ((DateTimeOffset)new DateTime(2024, 6, 15, 0, 0, 0, DateTimeKind.Utc))
            .ToUnixTimeMilliseconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

        var act = () => GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            time, timeRelation: null, resource);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_NonTimeEnabledLayer_TimeRange_RejectsWithArgumentException()
    {
        var resource = BuildNonTemporalResource();

        var act = () => GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "0,86400000", timeRelation: "esriTimeRelationOverlaps", resource);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_TimeEnabledLayer_ProducesPredicate()
    {
        // Control: a time-enabled layer still produces a real temporal predicate.
        var resource = BuildTemporalResource();

        var expression = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "0,86400000", timeRelation: null, resource);

        var negated = expression.Should().BeOfType<Honua.Core.Queries.Filters.UnaryExpression>().Subject;
        negated.Operator.Should().Be(Honua.Core.Queries.Filters.UnaryOperator.Not);
        var disjoint = negated.Operand.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>().Subject;
        disjoint.Operator.Should().Be(Honua.Core.Queries.Filters.BinaryOperator.Or);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("esriTimeRelationAfterStartTime", Honua.Core.Queries.Filters.BinaryOperator.GreaterThan)]
    [InlineData("esriTimeRelationBeforeStartTime", Honua.Core.Queries.Filters.BinaryOperator.LessThan)]
    [InlineData("esriTimeRelationAfterEndTime", Honua.Core.Queries.Filters.BinaryOperator.GreaterThan)]
    [InlineData("esriTimeRelationBeforeEndTime", Honua.Core.Queries.Filters.BinaryOperator.LessThan)]
    [InlineData("esriTimeRelationOverlaps", Honua.Core.Queries.Filters.BinaryOperator.And)]
    [InlineData("esriTimeRelationOverlapsStartWithinEnd", Honua.Core.Queries.Filters.BinaryOperator.And)]
    [InlineData("esriTimeRelationOverlapsEndWithinStart", Honua.Core.Queries.Filters.BinaryOperator.And)]
    [InlineData("esriTimeRelationAfterStartOverlapsEnd", Honua.Core.Queries.Filters.BinaryOperator.And)]
    [InlineData("afterStartOverlapsEnd", Honua.Core.Queries.Filters.BinaryOperator.And)]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_StandardGsrTimeRelations_ProduceAPredicate(
        string timeRelation,
        Honua.Core.Queries.Filters.BinaryOperator expectedOperator)
    {
        // All six standard GSR start/end-relative timeRelation spellings must map onto the
        // interval engine and produce a real predicate (not throw ArgumentException -> 400).
        var resource = BuildTemporalResource();

        var expression = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "0,86400000", timeRelation, resource);

        expression.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>()
            .Which.Operator.Should().Be(expectedOperator);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("afterStartTime", Honua.Core.Queries.Filters.BinaryOperator.GreaterThan, 0L)]
    [InlineData("beforeStartTime", Honua.Core.Queries.Filters.BinaryOperator.LessThan, 0L)]
    [InlineData("afterEndTime", Honua.Core.Queries.Filters.BinaryOperator.GreaterThan, 86400000L)]
    [InlineData("beforeEndTime", Honua.Core.Queries.Filters.BinaryOperator.LessThan, 86400000L)]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_StartEndRelativeShortSpellings_AreAccepted(
        string timeRelation,
        Honua.Core.Queries.Filters.BinaryOperator expectedOperator,
        long expectedBoundMs)
    {
        // The short (unprefixed) spellings are also accepted, mirroring
        // the existing case-insensitive vocabulary; none should throw ArgumentException.
        var resource = BuildTemporalResource();

        var expression = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "0,86400000", timeRelation, resource);

        var binary = expression.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>().Subject;
        binary.Operator.Should().Be(expectedOperator);
        binary.Left.Should().BeOfType<Honua.Core.Queries.Filters.PropertyReference>()
            .Which.PropertyName.Should().Be("start_time");
        binary.Right.Should().BeOfType<Honua.Core.Queries.Filters.Literal>()
            .Which.Value.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(expectedBoundMs));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("[1672527600000, 1728950400000]", "1672527600000,1728950400000", true, true)]
    [InlineData("[1672527600000,1728950400000]", "1672527600000,1728950400000", true, true)]
    [InlineData(" [ 1672527600000 , 1728950400000 ] ", "1672527600000,1728950400000", true, true)]
    [InlineData("[null, 1728950400000]", "null,1728950400000", false, true)]
    [InlineData("[1672527600000, null]", "1672527600000,null", true, false)]
    [InlineData("[\"2022-12-31T23:00:00Z\", \"2024-10-15T00:00:00Z\"]", "2022-12-31T23:00:00Z,2024-10-15T00:00:00Z", true, true)]
    [Operation(Operations.Query)]
    public void TryParseTimeParameter_BracketedExtent_ParsesToSameBoundsAsPlainExtent(
        string bracketed,
        string plain,
        bool hasStart,
        bool hasEnd)
    {
        // The GSR API for Python sends a layer's timeInfo.timeExtent as a JSON array.
        // 1672527600000 ms is 2022-12-31T23:00:00Z (2023-01-01T00:00:00Z = 1672531200000, less
        // one hour) and 1728950400000 ms is 2024-10-15T00:00:00Z (2024-01-01 = 1704067200000,
        // plus 288 days).
        var expectedStart = hasStart ? new DateTimeOffset(2022, 12, 31, 23, 0, 0, TimeSpan.Zero) : (DateTimeOffset?)null;
        var expectedEnd = hasEnd ? new DateTimeOffset(2024, 10, 15, 0, 0, 0, TimeSpan.Zero) : (DateTimeOffset?)null;

        GeoServicesTemporalQueryBuilder.TryParseTimeParameter(bracketed, out var bracketedStart, out var bracketedEnd)
            .Should().BeTrue();
        GeoServicesTemporalQueryBuilder.TryParseTimeParameter(plain, out var plainStart, out var plainEnd)
            .Should().BeTrue();

        bracketedStart.Should().Be(expectedStart);
        bracketedEnd.Should().Be(expectedEnd);
        plainStart.Should().Be(expectedStart);
        plainEnd.Should().Be(expectedEnd);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void TryParseTimeParameter_BracketedNullExtent_IsTheNoFilterForm()
    {
        GeoServicesTemporalQueryBuilder.TryParseTimeParameter("[null, null]", out var start, out var end)
            .Should().BeTrue();

        start.Should().BeNull();
        end.Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("[1672527600000, 1728950400000")]
    [InlineData("1672527600000, 1728950400000]")]
    [InlineData("[]")]
    [InlineData("[1672527600000]")]
    [InlineData("[1672527600000 1728950400000]")]
    [InlineData("[1672527600000, 1700000000000, 1728950400000]")]
    [InlineData("[[1672527600000, 1728950400000]]")]
    [InlineData("[1728950400000, 1672527600000]")]
    [InlineData("[yesterday, 1728950400000]")]
    [InlineData("[\"2022-12-31T23:00:00Z, 1728950400000]")]
    [InlineData("[,]")]
    [InlineData("[null,]")]
    [InlineData("[, 1728950400000]")]
    [InlineData("[\"\", 1728950400000]")]
    [Operation(Operations.Query)]
    public void TryParseTimeParameter_MalformedBracketedExtent_IsRejected(string time)
    {
        GeoServicesTemporalQueryBuilder.TryParseTimeParameter(time, out _, out _)
            .Should().BeFalse();

        var act = () => GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            time, timeRelation: null, BuildTemporalResource());

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_BracketedExtent_BuildsSamePredicateAsPlainExtent()
    {
        var resource = BuildTemporalResource();

        var bracketed = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "[1672527600000, 1728950400000]", timeRelation: null, resource);
        var plain = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
            "1672527600000,1728950400000", timeRelation: null, resource);

        bracketed.Should().NotBeNull();
        bracketed.Should().BeEquivalentTo(plain, options => options.RespectingRuntimeTypes());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(
        "esriTimeRelationOverlaps",
        Honua.Core.Queries.Filters.BinaryOperator.GreaterThanOrEqual,
        Honua.Core.Queries.Filters.BinaryOperator.LessThanOrEqual)]
    [InlineData(
        "esriTimeRelationAfterStartOverlapsEnd",
        Honua.Core.Queries.Filters.BinaryOperator.GreaterThan,
        Honua.Core.Queries.Filters.BinaryOperator.LessThanOrEqual)]
    [InlineData(
        "esriTimeRelationOverlapsStartWithinEnd",
        Honua.Core.Queries.Filters.BinaryOperator.GreaterThanOrEqual,
        Honua.Core.Queries.Filters.BinaryOperator.LessThan)]
    [Operation(Operations.Query)]
    public void BuildTemporalExpression_OverlapRelations_UseExpectedEndpointInclusivityForIntervalAndStartOnlyLayers(
        string timeRelation,
        Honua.Core.Queries.Filters.BinaryOperator expectedStartBoundOp,
        Honua.Core.Queries.Filters.BinaryOperator expectedEndBoundOp)
    {
        foreach (var resource in new[] { BuildIntervalTemporalResource(), BuildTemporalResource() })
        {
            var expression = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
                "0,86400000", timeRelation, resource);

            var and = expression.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>().Subject;
            and.Operator.Should().Be(Honua.Core.Queries.Filters.BinaryOperator.And);
            var startBound = and.Left.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>().Subject;
            var endBound = and.Right.Should().BeOfType<Honua.Core.Queries.Filters.BinaryExpression>().Subject;
            startBound.Operator.Should().Be(expectedStartBoundOp);
            endBound.Operator.Should().Be(expectedEndBoundOp);
        }
    }

    private static MetadataV2Object BuildIntervalTemporalResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-interval", Name = "interval_layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "start_time", Type = MetadataV2FieldType.DateTime },
                new MetadataV2Field { Name = "end_time", Type = MetadataV2FieldType.DateTime },
            ],
            Temporal = new MetadataV2ObjectTemporal
            {
                StartTimeField = "start_time",
                EndTimeField = "end_time",
            },
        };

    private static MetadataV2Object BuildNonTemporalResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-non-temporal", Name = "plain_layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
            // No Temporal configuration: the layer is not time-enabled.
        };

    private static MetadataV2Object BuildTemporalResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-temporal", Name = "time_layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "start_time", Type = MetadataV2FieldType.DateTime },
            ],
            Temporal = new MetadataV2ObjectTemporal
            {
                StartTimeField = "start_time",
            },
        };
}
