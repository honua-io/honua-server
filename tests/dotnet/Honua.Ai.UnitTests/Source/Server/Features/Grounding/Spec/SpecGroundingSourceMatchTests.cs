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

    private static string? SourceRef(SourceBinding source)
        => (source.Properties.Fields.Single(field => field.Key == "ref").Value as LiteralNode)?.String;

    private static Task<SpecGroundingResult> MutateAsync(SpecGroundingHarness harness, SpecDocument spec, string turn)
        => harness.Service.MutateAsync(spec, turn, context: null, clarificationAnswer: null, principal: null, CancellationToken.None);
}
