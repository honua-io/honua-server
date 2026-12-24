// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Geometries;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Geometries;

public sealed class EnvelopeIndexTests
{
    [UnitTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(5_000)]
    public void Query_FindsTheItemsThatALinearScanFinds(int count)
    {
        var random = new Random(count);
        var items = Enumerable.Range(0, count).Select(_ => RandomEnvelope(random)).ToArray();
        var index = new EnvelopeIndex<Envelope>(items, static item => item);

        for (var i = 0; i < 50; i++)
        {
            var area = RandomEnvelope(random);
            var visitor = new Collector(maxGroups: int.MaxValue);
            index.Query(area, visitor);
            visitor.Items.Should().BeEquivalentTo(items.Where(area.Intersects));
        }
    }

    [UnitTest]
    public void Query_VisitorThatRefusesAGroup_EndsTheQuery()
    {
        var items = Enumerable.Range(0, 1_000).Select(i => new Envelope(i, i + 1, 0, 1)).ToArray();
        var visitor = new Collector(maxGroups: 5);

        new EnvelopeIndex<Envelope>(items, static item => item).Query(new Envelope(0, 1_000, 0, 1), visitor);

        visitor.Items.Should().NotBeEmpty().And.HaveCountLessThan(5 * 16);
    }

    [UnitTest]
    public void Query_ItemsInOrderWithEqualCentres_ComparesFewGroups()
    {
        var items = Enumerable.Range(0, 20_000).Select(i => new Envelope(0, 1_000, i, i + 0.5)).ToArray();
        var visitor = new Collector(maxGroups: 10);

        new EnvelopeIndex<Envelope>(items, static item => item).Query(items[9_000], visitor);

        visitor.Items.Should().ContainSingle().Which.Should().Be(items[9_000]);
        visitor.EnterGroup().Should().BeTrue("the query used fewer groups than allowed");
    }

    [UnitTest]
    public void Query_AfterEachAddedItem_FindsTheItemsThatALinearScanFinds()
    {
        var random = new Random(7);
        var items = Enumerable.Range(0, 20).Select(_ => RandomEnvelope(random)).ToList();
        var index = new GrowingEnvelopeIndex<Envelope>(items, static item => item);

        for (var i = 0; i < 300; i++)
        {
            items.Add(RandomEnvelope(random));
            index.Add(items[^1]);
            var area = RandomEnvelope(random);
            var visitor = new Collector(maxGroups: int.MaxValue);
            index.Query(area, visitor);
            visitor.Items.Should().BeEquivalentTo(items.Where(area.Intersects));
        }
    }

    private static Envelope RandomEnvelope(Random random)
    {
        var corner = new Coordinate(random.NextDouble() * 100, random.NextDouble() * 100);
        return new Envelope(corner.X, corner.X + (random.NextDouble() * 5), corner.Y, corner.Y + (random.NextDouble() * 5));
    }

    private sealed class Collector(int maxGroups) : IEnvelopeIndexVisitor<Envelope>
    {
        private int _groups;

        public List<Envelope> Items { get; } = [];

        public bool EnterGroup() => ++_groups <= maxGroups;

        public void Visit(Envelope item) => Items.Add(item);
    }
}
