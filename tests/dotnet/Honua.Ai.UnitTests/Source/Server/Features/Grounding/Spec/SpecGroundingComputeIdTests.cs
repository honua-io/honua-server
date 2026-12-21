// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingComputeIdTests
{
    private const string ParksSchoolsParcels =
        """
        grammar "v1.0"
        source parks { type = "layer", ref = "catalog:layer:1" }
        source schools { type = "layer", ref = "catalog:layer:2" }
        source parcels { type = "layer", ref = "catalog:layer:3" }
        """;

    [Fact]
    public async Task Mutate_SecondWithinOfSameTargetAtNewDistance_JoinsAgainstNewBuffer()
    {
        using var harness = CreateHarness();
        var first = await MutateAsync(harness, harness.Parse(ParksSchoolsParcels), "schools within 1 km of parks in epsg:3857");

        var second = await MutateAsync(harness, first.Mutation!.NextSpec, "parcels within 500 m of parks in epsg:3857");

        second.ErrorKind.Should().BeNull();
        using var payload = JsonDocument.Parse(second.Mutation!.NextSpecCanonicalJson);
        var compute = payload.RootElement.GetProperty("compute").EnumerateArray().ToArray();
        var parcelJoin = compute.Single(step =>
            step.GetProperty("op").GetString() == "spatial_join" &&
            step.GetProperty("inputs").GetProperty("left").GetString() == "@parcels");
        var bufferId = parcelJoin.GetProperty("inputs").GetProperty("right").GetString()!.TrimStart('@');
        var buffer = compute.Single(step => step.GetProperty("id").GetString() == bufferId);
        buffer.GetProperty("params").GetProperty("distance").GetProperty("value").GetDouble().Should().Be(500);
        buffer.GetProperty("params").GetProperty("distance").GetProperty("unit").GetString().Should().Be("m");
    }

    [Fact]
    public async Task Mutate_SecondBufferOfSameTargetAtNewDistance_AddsSecondBufferStep()
    {
        using var harness = CreateHarness();
        var first = await MutateAsync(harness, harness.Parse(ParksSchoolsParcels), "buffer parks by 500 m in epsg:3857");

        var second = await MutateAsync(harness, first.Mutation!.NextSpec, "buffer parks by 1 km in epsg:3857");

        second.ErrorKind.Should().BeNull();
        second.Mutation!.NextSpec.Compute.Select(step => step.Id).Should().HaveCount(2);
        second.Mutation.NextSpec.Compute.Select(step => step.Id).Should().OnlyHaveUniqueItems();
        DistanceOf(second.Mutation.NextSpec.Compute[1]).Should().Be((1d, "km"));
    }

    [Fact]
    public async Task Mutate_RepeatedIdenticalBuffer_ReusesExistingStep()
    {
        using var harness = CreateHarness();
        var first = await MutateAsync(harness, harness.Parse(ParksSchoolsParcels), "buffer parks by 500 m in epsg:3857");

        var second = await MutateAsync(harness, first.Mutation!.NextSpec, "buffer parks by 500 m in epsg:3857");

        second.ErrorKind.Should().BeNull();
        second.Mutation!.NextSpec.Compute.Select(step => step.Id).Should().ContainSingle();
    }

    [Fact]
    public async Task Mutate_ExplicitComputeIdWithDifferentSettings_ReturnsInvalidMutation()
    {
        using var harness = CreateHarness();
        var first = await MutateAsync(harness, harness.Parse(ParksSchoolsParcels), "buffer parks by 500 m in epsg:3857 as park_zone");

        var second = await MutateAsync(harness, first.Mutation!.NextSpec, "buffer parks by 1 km in epsg:3857 as park_zone");

        second.ErrorKind.Should().Be(SpecGroundingErrorKind.InvalidMutation);
        second.Mutation.Should().BeNull();
    }

    private static (double Value, string Unit) DistanceOf(ComputeStep step)
    {
        var distance = step.Parameters!.Fields.Single(field => field.Key == "distance").Value as LiteralNode;
        return (distance!.Number!.Value, distance.Unit!);
    }

    private static SpecGroundingHarness CreateHarness()
        => new(
            SpecGroundingTestSupport.CreateLayer(1, "Parks"),
            SpecGroundingTestSupport.CreateLayer(2, "Schools"),
            SpecGroundingTestSupport.CreateLayer(3, "Parcels"));

    private static Task<SpecGroundingResult> MutateAsync(SpecGroundingHarness harness, SpecDocument spec, string turn)
        => harness.Service.MutateAsync(spec, turn, context: null, clarificationAnswer: null, principal: null, CancellationToken.None);
}
