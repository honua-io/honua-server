// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingSourceIdTests
{
    [Theory]
    [InlineData("use hospitals as hospitals. buffer hospitals by 500.m in epsg:3857", "hospitals")]
    [InlineData("use hospitals as site_a. buffer site_a by 500.m in epsg:3857", "site_a")]
    [InlineData("source main_roads uses dataset Hospitals. buffer main_roads by 500.m in epsg:3857", "main_roads")]
    public async Task Mutate_ExplicitSourceId_IsKeptAsTypedForLaterClauses(string turn, string expectedId)
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Hospitals"));

        var result = await MutateAsync(harness, SpecGroundingTestSupport.CreateEmptySpecDocument(), turn);

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Sources.Select(source => source.Id).Should().Equal(expectedId);
    }

    [Fact]
    public async Task Mutate_GeneratedSourceId_CanBeReferencedByItsDatasetName()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Hospitals"));

        var result = await MutateAsync(
            harness,
            SpecGroundingTestSupport.CreateEmptySpecDocument(),
            "use hospitals. buffer hospitals by 500.m in epsg:3857");

        result.ErrorKind.Should().BeNull(result.ErrorMessage);
        result.Mutation!.NextSpec.Sources.Select(source => source.Id).Should().Equal("hospitals");
    }

    private static Task<SpecGroundingResult> MutateAsync(SpecGroundingHarness harness, SpecDocument spec, string turn)
        => harness.Service.MutateAsync(spec, turn, context: null, clarificationAnswer: null, principal: null, CancellationToken.None);
}
