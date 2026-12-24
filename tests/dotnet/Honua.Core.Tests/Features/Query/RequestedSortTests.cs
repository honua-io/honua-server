// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Query;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.Query;

public sealed class RequestedSortTests
{
    private static readonly Row[] _rows = [new("b", 1), new("a", 1), new("a", 2), new("b", 1) { Id = 4 }];

    [UnitTest]
    public void Apply_SeveralTerms_SortsByEachInTurnAndKeepsTheOrderOfTies()
    {
        var sorted = RequestedSort.Apply(_rows, [Term("name"), Term("rank") with { Descending = true }]);

        sorted.Should().Equal(_rows[2], _rows[1], _rows[0], _rows[3]);
    }

    [UnitTest]
    public void Apply_RepeatedTerm_KeepsTheFirstDirection()
    {
        var sorted = RequestedSort.Apply(_rows, [Term("rank"), Term("rank") with { Descending = true }]);

        sorted.Select(row => row.Rank).Should().BeInAscendingOrder();
    }

    [UnitTest]
    public void Apply_MaximumNumberOfSortTermsOnASmallThreadStack_SortsTheRows()
    {
        var terms = Enumerable.Range(0, RequestedSort.MaxTerms).Select(i => Term("rank") with { Name = $"rank{i}" });

        SmallStackThread.Run(() => RequestedSort.Apply(_rows, terms)).Select(row => row.Rank).Should().BeInAscendingOrder();
    }

    [UnitTheory]
    [InlineData(1)]
    [InlineData(RequestedSort.MaxTerms)]
    public void ExceedsMaxTerms_UpToTheLimit_IsFalse(int termCount)
        => RequestedSort.ExceedsMaxTerms(NameTerms(termCount)).Should().BeFalse();

    [UnitTest]
    public void ExceedsMaxTerms_OneTermOverTheLimit_IsTrue()
        => RequestedSort.ExceedsMaxTerms(NameTerms(RequestedSort.MaxTerms + 1)).Should().BeTrue();

    [UnitTest]
    public void ExceedsMaxTerms_EmptyEntriesBesideTheLimit_IsFalse()
        => RequestedSort.ExceedsMaxTerms($"{NameTerms(RequestedSort.MaxTerms)}, ,").Should().BeFalse();

    private static string NameTerms(int termCount) => string.Join(',', Enumerable.Repeat("name", termCount));

    private static SortTerm<Row> Term(string name) => new(
        name,
        row => name == "name" ? row.Name : row.Rank,
        Comparer<object?>.Default);

    private sealed record Row(string Name, int Rank)
    {
        public int Id { get; init; }
    }
}
