// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingSourceIdTests
{
    [Theory]
    [InlineData("use hospitals as hospitals. buffer hospitals by 500.m in epsg:3857", "hospitals")]
    [InlineData("use hospitals as site_a. buffer site_a by 500.m in epsg:3857", "site_a")]
    [InlineData("source main_roads uses dataset Hospitals. buffer main_roads by 500.m in epsg:3857", "main_roads")]
    [InlineData("use hospitals as Site_A. buffer site_a by 500.m in epsg:3857", "site_a")]
    public async Task Mutate_ExplicitSourceId_IsKeptAsTypedForLaterClauses(string turn, string expectedId)
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Hospitals"));

        var result = await harness.MutateAsync(SpecGroundingTestSupport.CreateEmptySpecDocument(), turn);

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Sources.Select(source => source.Id).Should().Equal(expectedId);
    }

    [Fact]
    public async Task Mutate_GeneratedSourceId_CanBeReferencedByItsDatasetName()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Hospitals"));

        var result = await harness.MutateAsync(
            SpecGroundingTestSupport.CreateEmptySpecDocument(),
            "use hospitals. buffer hospitals by 500.m in epsg:3857");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Sources.Select(source => source.Id).Should().Equal("hospitals");
    }

    [Fact]
    public async Task Mutate_ExplicitSourceIdDifferingOnlyInCase_ReturnsInvalidMutation()
    {
        using var harness = new SpecGroundingHarness(
            SpecGroundingTestSupport.CreateLayer(1, "Parks"),
            SpecGroundingTestSupport.CreateLayer(2, "Playgrounds"));
        var spec = harness.Parse(
            """
            grammar "v1.0"
            source parks { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.MutateAsync(spec, "use playgrounds as Parks");

        result.ErrorKind.Should().Be(SpecGroundingErrorKind.InvalidMutation);
        result.Mutation.Should().BeNull();
    }
}
