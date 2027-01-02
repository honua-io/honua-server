// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Core.Tests.Queries.Filters.OData;

[Trait("Tier", "Fast")]
public sealed class ODataInListFilterTests
{
    private readonly ODataFilterParser _parser = new();

    [Theory]
    [InlineData("A in (1, null)", """{"A":1}""")]
    [InlineData("A in (1, null)", """{"A":null}""")]
    [InlineData("A in (null)", """{"A":null}""")]
    [InlineData("A in (B)", """{"A":null,"B":null}""")]
    [InlineData("A in (B)", """{"A":1,"B":1}""")]
    [InlineData("A in (1, B)", """{"A":null,"B":null}""")]
    [InlineData("A in (1, B)", """{"A":1,"B":null}""")]
    [InlineData("A in (null, B)", """{"A":null,"B":2}""")]
    public void Parse_InList_MatchesTheRowAndItsNegationDoesNot(string filter, string row)
    {
        Evaluate(filter, row).Should().BeTrue();
        Evaluate($"not ({filter})", row).Should().BeFalse();
    }

    [Theory]
    [InlineData("A in (1, null)", """{"A":2}""")]
    [InlineData("A in (null)", """{"A":1}""")]
    [InlineData("A in (B)", """{"A":null,"B":1}""")]
    [InlineData("A in (B)", """{"A":1,"B":null}""")]
    [InlineData("A in (B)", """{"A":1,"B":2}""")]
    [InlineData("A in (1, B)", """{"A":null,"B":1}""")]
    [InlineData("A in (1, B)", """{"A":3,"B":2}""")]
    [InlineData("A in (null, B)", """{"A":3,"B":2}""")]
    public void Parse_InList_SkipsTheRowAndItsNegationMatches(string filter, string row)
    {
        Evaluate(filter, row).Should().BeFalse();
        Evaluate($"not ({filter})", row).Should().BeTrue();
    }

    [Fact]
    public void Parse_InListWithManyPropertyOperands_StaysWithinTheDepthLimit()
    {
        var members = string.Join(", ", Enumerable.Range(0, 64).Select(static index => $"P{index}"));

        Evaluate($"A in ({members})", """{"A":3,"P63":3}""").Should().BeTrue();
        Evaluate($"A in ({members})", """{"A":4,"P63":3}""").Should().BeFalse();
    }

    private bool Evaluate(string filter, string row)
        => InMemoryFilterEvaluator.Evaluate(
            _parser.Parse(filter),
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row)!);
}
