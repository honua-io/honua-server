// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

// An envelope index that accepts items between queries. Added items collect in small packed indexes that
// merge into larger ones of about double the size, so there are never more than a few to query.
public sealed class GrowingEnvelopeIndex<T>
{
    private const int MaxRecentItems = 16;

    private readonly Func<T, Envelope> _envelopeOf;
    private readonly Stack<EnvelopeIndex<T>> _packed = new();
    private readonly List<T> _recent = [];

    public GrowingEnvelopeIndex(IEnumerable<T> items, Func<T, Envelope> envelopeOf)
    {
        _envelopeOf = envelopeOf;
        _packed.Push(new EnvelopeIndex<T>(items, envelopeOf));
    }

    public void Add(T item)
    {
        _recent.Add(item);
        if (_recent.Count < MaxRecentItems)
        {
            return;
        }

        IReadOnlyList<T> merged = [.. _recent];
        while (_packed.TryPeek(out var last) && last.Items.Count <= merged.Count)
        {
            merged = [.. _packed.Pop().Items, .. merged];
        }

        _packed.Push(new EnvelopeIndex<T>(merged, _envelopeOf));
        _recent.Clear();
    }

    public void Query(Envelope area, IEnvelopeIndexVisitor<T> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);

        foreach (var packed in _packed)
        {
            packed.Query(area, visitor);
        }

        if (_recent.Count == 0 || !visitor.EnterGroup())
        {
            return;
        }

        foreach (var item in _recent.Where(item => _envelopeOf(item).Intersects(area)))
        {
            visitor.Visit(item);
        }
    }
}
