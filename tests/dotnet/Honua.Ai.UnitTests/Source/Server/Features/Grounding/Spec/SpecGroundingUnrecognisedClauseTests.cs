// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingUnrecognisedClauseTests
{
    [Fact]
    public async Task Mutate_UnrecognisedClauseBesideSupportedClause_ReturnsUnresolvableNamingClause()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Parcels"));
        var currentSpec = harness.Parse(
            """
            grammar "v1.0"
            source parcels { type = "layer", ref = "catalog:layer:1" }
            """);

        var result = await harness.Service.MutateAsync(
            currentSpec,
            "Exclude vacant lots. Buffer parcels by 500 m in epsg:3857",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);

        result.ErrorKind.Should().Be(SpecGroundingErrorKind.Unresolvable);
        result.ErrorMessage.Should().Contain("Exclude vacant lots");
        result.Mutation.Should().BeNull();
    }
}
