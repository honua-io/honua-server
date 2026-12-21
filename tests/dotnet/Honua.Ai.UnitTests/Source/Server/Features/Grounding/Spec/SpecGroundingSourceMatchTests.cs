// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingSourceMatchTests
{
    [Fact]
    public async Task Mutate_DatasetNameContainingExistingSourceId_BindsCatalogDataset()
    {
        using var harness = new SpecGroundingHarness(
            SpecGroundingTestSupport.CreateLayer(1, "Roads"),
            SpecGroundingTestSupport.CreateLayer(2, "Parks"),
            SpecGroundingTestSupport.CreateLayer(3, "Railroads"));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source roads { type = "layer", ref = "catalog:layer:1" }
            source parks { type = "layer", ref = "catalog:layer:2" }
            """);

        var result = await MutateAsync(harness, currentSpec, "railroads within 500 m of parks in epsg:3857");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        var nextSpec = result.Mutation!.NextSpec;
        nextSpec.Sources.Should().Contain(source => SourceRef(source) == "catalog:layer:3");
        var railroadsId = nextSpec.Sources.Single(source => SourceRef(source) == "catalog:layer:3").Id;
        var join = nextSpec.Compute.Single(step => step.OperatorName == "spatial_join");
        join.Inputs!.Fields.Single(field => field.Key == "left").Value
            .Should().BeOfType<ReferenceNode>().Which.Root.Should().Be(railroadsId);
    }

    [Fact]
    public async Task Mutate_UseDatasetWhoseNameContainsShortSourceId_AddsCatalogDataset()
    {
        using var harness = new SpecGroundingHarness(
            SpecGroundingTestSupport.CreateLayer(1, "Hospitals"),
            SpecGroundingTestSupport.CreateLayer(2, "Rivers"));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source er { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await MutateAsync(harness, currentSpec, "use rivers");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Sources.Should().Contain(source => SourceRef(source) == "catalog:layer:2");
    }

    [Theory]
    [InlineData("school within 500 m of parks in epsg:3857", "schools")]
    [InlineData("schools within 1 km of the flood zones in epsg:3857", "flood_zones")]
    [InlineData("schools within 1 km of flood zone in epsg:3857", "flood_zones")]
    [InlineData("schools within 1 km of hospital in epsg:3857", "hospitals")]
    public async Task Mutate_SingularOrArticlePhraseForExistingSource_ReusesSource(string turn, string reusedSourceId)
    {
        using var harness = CreateFourLayerHarness();
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source schools { type = "layer", ref = "catalog:layer:1", title = "Schools" }
            source parks { type = "layer", ref = "catalog:layer:2", title = "Parks" }
            source flood_zones { type = "layer", ref = "catalog:layer:3", title = "Flood Zones" }
            source hospitals { type = "layer", ref = "catalog:layer:4", title = "Hospitals" }
            """);

        var result = await MutateAsync(harness, currentSpec, turn);

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        var nextSpec = result.Mutation!.NextSpec;
        nextSpec.Sources.Select(source => source.Id).Should().BeEquivalentTo(currentSpec.Sources.Select(source => source.Id));
        nextSpec.Compute.SelectMany(step => step.Inputs!.Fields)
            .Select(field => field.Value).OfType<ReferenceNode>()
            .Should().Contain(reference => reference.Root == reusedSourceId);
    }

    [Fact]
    public async Task Mutate_UseSingularOfGeneratedSource_ReusesSourceForLaterBuffer()
    {
        using var harness = CreateFourLayerHarness();
        var first = await MutateAsync(harness, harness.Parse("grammar \"v1.0\""), "use hospitals");

        var second = await MutateAsync(harness, first.Mutation!.NextSpec, "use hospital. buffer hospitals by 1 km in epsg:3857");

        second.ErrorKind.Should().BeNull(second.ErrorMessage);
        second.Mutation!.NextSpec.Sources.Should().ContainSingle()
            .Which.Id.Should().Be("hospitals");
    }

    [Fact]
    public async Task Mutate_PhraseNamingCatalogLayerThatContainsSourceId_AddsCatalogLayer()
    {
        using var harness = new SpecGroundingHarness(
            SpecGroundingTestSupport.CreateLayer(1, "Roads"),
            SpecGroundingTestSupport.CreateLayer(2, "Parks"),
            SpecGroundingTestSupport.CreateLayer(3, "Main Roads"));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source roads { type = "layer", ref = "catalog:layer:1" }
            source parks { type = "layer", ref = "catalog:layer:2" }
            """);

        var result = await MutateAsync(harness, currentSpec, "main roads within 500 m of parks in epsg:3857");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        var nextSpec = result.Mutation!.NextSpec;
        var mainRoadsId = nextSpec.Sources.Single(source => SourceRef(source) == "catalog:layer:3").Id;
        var join = nextSpec.Compute.Single(step => step.OperatorName == "spatial_join");
        join.Inputs!.Fields.Single(field => field.Key == "left").Value
            .Should().BeOfType<ReferenceNode>().Which.Root.Should().Be(mainRoadsId);
    }

    [Fact]
    public async Task Mutate_PhraseContainingSourceIdWithNoExactCatalogLayer_BindsExistingSource()
    {
        using var harness = new SpecGroundingHarness(
            SpecGroundingTestSupport.CreateLayer(1, "Roads"),
            SpecGroundingTestSupport.CreateLayer(2, "Parks"));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source roads { type = "layer", ref = "catalog:layer:1" }
            source parks { type = "layer", ref = "catalog:layer:2" }
            """);

        var result = await MutateAsync(harness, currentSpec, "main roads within 500 m of parks in epsg:3857");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        var nextSpec = result.Mutation!.NextSpec;
        nextSpec.Sources.Should().HaveCount(2);
        nextSpec.Compute.Single(step => step.OperatorName == "spatial_join").Inputs!.Fields
            .Single(field => field.Key == "left").Value
            .Should().BeOfType<ReferenceNode>().Which.Root.Should().Be("roads");
    }

    private static SpecGroundingHarness CreateFourLayerHarness()
        => new(
            SpecGroundingTestSupport.CreateLayer(1, "Schools"),
            SpecGroundingTestSupport.CreateLayer(2, "Parks"),
            SpecGroundingTestSupport.CreateLayer(3, "Flood Zones"),
            SpecGroundingTestSupport.CreateLayer(4, "Hospitals"));

    private static string? SourceRef(SourceBinding source)
        => (source.Properties.Fields.Single(field => field.Key == "ref").Value as LiteralNode)?.String;

    private static Task<SpecGroundingResult> MutateAsync(SpecGroundingHarness harness, SpecDocument spec, string turn)
        => harness.Service.MutateAsync(spec, turn, context: null, clarificationAnswer: null, principal: null, CancellationToken.None);
}
