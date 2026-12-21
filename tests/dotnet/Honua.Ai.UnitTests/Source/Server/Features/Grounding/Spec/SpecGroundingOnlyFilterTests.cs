// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingOnlyFilterTests
{
    [Theory]
    [InlineData("zone", "only AE zones", "zone = 'AE'")]
    [InlineData("zone", "only AE zone", "zone = 'AE'")]
    [InlineData("zoning", "only residential parcels", "zoning = 'residential'")]
    [InlineData("status", "only status = active", "status = 'active'")]
    [InlineData("status", "only status = 'on hold'", "status = 'on hold'")]
    [InlineData("zone", "only AE", "zone = 'AE'")]
    [InlineData("zone", "only 'AE zones'", "zone = 'AE zones'")]
    [InlineData("zone", "only 'Zone'", "zone = 'Zone'")]
    public async Task Mutate_OnlyClause_UsesOnlyTheValueWords(string fieldName, string turn, string expectedCql2)
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(
            1,
            "Parcels",
            fields:
            [
                SpecGroundingTestSupport.Field("objectid", MetadataV2FieldType.Integer, nullable: false),
                SpecGroundingTestSupport.Field(fieldName, MetadataV2FieldType.String, length: 32)
            ]));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source parcels { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.Service.MutateAsync(
            currentSpec,
            turn,
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Scopes.Should().ContainSingle()
            .Which.Where.Should().BeOfType<Cql2Expression>()
            .Which.Cql2Text.Should().Be(expectedCql2);
    }

    public static TheoryData<OnlyFilterCase> SourceAndLayerWordCases => new()
    {
        new OnlyFilterCase(new FilteredSource("Public and Private Schools", "schools"), "only private", "type = 'private'"),
        new OnlyFilterCase(new FilteredSource("Hazard Areas", "flood_zones"), "only AE flood zones", "zone = 'AE'"),
    };

    [Theory]
    [MemberData(nameof(SourceAndLayerWordCases))]
    public async Task Mutate_OnlyClause_SeparatesValueWordsFromSourceAndLayerWords(OnlyFilterCase filterCase)
    {
        var fieldName = filterCase.ExpectedCql2.Split(' ')[0];
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(
            1,
            filterCase.Source.LayerName,
            fields:
            [
                SpecGroundingTestSupport.Field("objectid", MetadataV2FieldType.Integer, nullable: false),
                SpecGroundingTestSupport.Field(fieldName, MetadataV2FieldType.String, length: 32)
            ]));
        var currentSpec = harness.Parse(
            $$"""
            grammar "v1.0"
            source {{filterCase.Source.SourceId}} { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.MutateAsync(currentSpec, filterCase.Turn);

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Scopes.Should().ContainSingle()
            .Which.Where.Should().BeOfType<Cql2Expression>()
            .Which.Cql2Text.Should().Be(filterCase.ExpectedCql2);
    }

    [Fact]
    public async Task Mutate_OnlyClauseNamingTheSource_DoesNotPickAColumnByTheSourceName()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(
            1,
            "Parcels",
            fields:
            [
                SpecGroundingTestSupport.Field("objectid", MetadataV2FieldType.Integer, nullable: false),
                SpecGroundingTestSupport.Field("parcel_id", MetadataV2FieldType.String, length: 32),
                SpecGroundingTestSupport.Field("zoning", MetadataV2FieldType.String, length: 32)
            ]));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source parcels { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.MutateAsync(currentSpec, "only residential parcels");

        result.Mutation.Should().BeNull();
        result.Clarification!.Request.Questions[0].QuestionId.Should().Be("column.selection");
    }

    [Fact]
    public async Task Mutate_OnlyClauseNamingUnknownField_ReturnsInvalidMutation()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(
            1,
            "Parcels",
            fields:
            [
                SpecGroundingTestSupport.Field("objectid", MetadataV2FieldType.Integer, nullable: false),
                SpecGroundingTestSupport.Field("zone", MetadataV2FieldType.String, length: 32)
            ]));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source parcels { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.Service.MutateAsync(
            currentSpec,
            "only secret = x",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);

        result.ErrorKind.Should().Be(SpecGroundingErrorKind.InvalidMutation);
        result.Mutation.Should().BeNull();
    }

    public sealed record FilteredSource(string LayerName, string SourceId);

    public sealed record OnlyFilterCase(FilteredSource Source, string Turn, string ExpectedCql2);
}
