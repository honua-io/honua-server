// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

public interface IEnvelopeIndexVisitor<in T>
{
    // Called before a group of envelopes is compared with the query. False ends the query.
    bool EnterGroup();

    void Visit(T item);
}

// A packed tree of envelopes. The indexes of the topology library only report matches, so a query that
// compares many envelopes and matches none looks free; this one reports every group it compares.
public sealed class EnvelopeIndex<T>
{
    private const int GroupSize = 16;

    private readonly T[] _items;

    // The first level holds the envelopes of the items, each next level those of the groups below it.
    private readonly List<Envelope[]> _levels = [];

    public EnvelopeIndex(IEnumerable<T> items, Func<T, Envelope> envelopeOf)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(envelopeOf);

        _items = SortIntoTiles(items.ToArray(), envelopeOf);
        var level = Array.ConvertAll(_items, item => envelopeOf(item));
        _levels.Add(level);
        while (level.Length > GroupSize)
        {
            level = level.Chunk(GroupSize).Select(Union).ToArray();
            _levels.Add(level);
        }
    }

    internal IReadOnlyList<T> Items => _items;

    public void Query(Envelope area, IEnvelopeIndexVisitor<T> visitor)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(visitor);

        var pending = new Stack<(int Level, int Group)>();
        pending.Push((_levels.Count - 1, 0));
        while (pending.TryPop(out var next) && visitor.EnterGroup())
        {
            var (level, group) = next;
            var envelopes = _levels[level];
            var end = Math.Min((group + 1) * GroupSize, envelopes.Length);
            for (var i = group * GroupSize; i < end; i++)
            {
                if (!envelopes[i].Intersects(area))
                {
                    continue;
                }

                if (level == 0)
                {
                    visitor.Visit(_items[i]);
                }
                else
                {
                    pending.Push((level - 1, i));
                }
            }
        }
    }

    // Vertical strips of about equal width and height in groups, each sorted from bottom to top.
    private static T[] SortIntoTiles(T[] items, Func<T, Envelope> envelopeOf)
    {
        var groups = (items.Length + GroupSize - 1) / GroupSize;
        var stripSize = Math.Max((int)Math.Ceiling(Math.Sqrt(groups)), 1) * GroupSize;
        Array.Sort(SortKeys(items, item => envelopeOf(item).MinX + envelopeOf(item).MaxX), items);
        var bottomUp = SortKeys(items, item => envelopeOf(item).MinY + envelopeOf(item).MaxY);
        for (var start = 0; start < items.Length; start += stripSize)
        {
            Array.Sort(bottomUp, items, start, Math.Min(stripSize, items.Length - start));
        }

        return items;
    }

    // Items with equal centres keep their order, which often is the order they lie in.
    private static (double Centre, int Position)[] SortKeys(T[] items, Func<T, double> centreOf)
        => items.Select((item, position) => (centreOf(item), position)).ToArray();

    private static Envelope Union(Envelope[] envelopes)
    {
        var union = new Envelope();
        foreach (var envelope in envelopes)
        {
            union.ExpandToInclude(envelope);
        }

        return union;
    }
}
