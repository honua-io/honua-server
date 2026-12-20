// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecMutationApplierTests
{
    [Theory]
    [InlineData("250.ms", SpecTypeKind.Duration, "ms", 250d)]
    [InlineData("2.km2", SpecTypeKind.Area, "km2", 2d)]
    public void Apply_AddComputeMutation_PreservesGrammarUnitSemantics(
        string literalText,
        SpecTypeKind expectedKind,
        string expectedUnit,
        double expectedValue)
    {
        var applier = new SpecMutationApplier();
        var document = applier.Apply(
            CreateEmptySpecDocument(),
            new SpecMutation[]
            {
                new AddComputeMutation(
                    "derived",
                    "buffer",
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["measure"] = literalText
                    })
            });

        var literal = document.Compute.Single().Parameters!.Fields.Single(field => field.Key == "measure").Value
            .Should().BeOfType<LiteralNode>().Subject;

        literal.Kind.Should().Be(expectedKind);
        literal.Unit.Should().Be(expectedUnit);
        literal.Number.Should().Be(expectedValue);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e500")]
    [InlineData("-1e500")]
    public void Apply_AddComputeMutation_DoesNotAcceptNonFiniteNumbers(string rawValue)
    {
        var applier = new SpecMutationApplier();
        var document = applier.Apply(
            CreateEmptySpecDocument(),
            new SpecMutation[]
            {
                new AddComputeMutation(
                    "derived",
                    "buffer",
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["factor"] = rawValue
                    })
            });

        var literal = document.Compute.Single().Parameters!.Fields.Single(field => field.Key == "factor").Value
            .Should().BeOfType<LiteralNode>().Subject;

        literal.Kind.Should().Be(SpecTypeKind.String);
        literal.String.Should().Be(rawValue);
    }

    [Fact]
    public void Apply_AddComputeMutation_DoesNotAcceptOverflowedUnitLiteral()
    {
        var rawValue = "1" + new string('0', 400) + ".km";
        var applier = new SpecMutationApplier();
        var document = applier.Apply(
            CreateEmptySpecDocument(),
            new SpecMutation[]
            {
                new AddComputeMutation(
                    "derived",
                    "buffer",
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["distance"] = rawValue
                    })
            });

        var literal = document.Compute.Single().Parameters!.Fields.Single(field => field.Key == "distance").Value
            .Should().BeOfType<LiteralNode>().Subject;

        literal.Kind.Should().Be(SpecTypeKind.String);
        literal.String.Should().Be(rawValue);
    }

    private static SpecDocument CreateEmptySpecDocument()
        => new(
            SourceSpan.Synthetic,
            SpecGrammarVersion.Current,
            SourceSpan.Synthetic,
            "analysis",
            null,
            ImmutableArray<SourceBinding>.Empty,
            ImmutableArray<ScopeClause>.Empty,
            ImmutableArray<ComputeStep>.Empty,
            null,
            ImmutableArray<OutputBinding>.Empty,
            ImmutableDictionary<string, string>.Empty);
}
