// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index;
using NetTopologySuite.Index.Quadtree;
using NetTopologySuite.Index.Strtree;

namespace Honua.Protocols.GeoServices;

internal sealed class ShellContainmentBudget(long limit)
{
    private long _remaining = limit;
    private bool _exceeded;

    public bool TryConsume()
    {
        if (_remaining <= 0)
        {
            _exceeded = true;
            return false;
        }

        _remaining--;
        return true;
    }

    public void ConsumeOrThrow()
    {
        if (!TryConsume())
        {
            throw new ArgumentException("Polygon geometry exceeds shell containment complexity limit.");
        }
    }

    public void ThrowIfExceeded()
    {
        if (_exceeded)
        {
            throw new ArgumentException("Polygon geometry exceeds shell containment complexity limit.");
        }
    }
}

internal sealed class ShellContainmentLookup
{
    // Caps cumulative envelope-overlap candidates across hole assignment and nested-shell detection
    // so stacked or concentric rings cannot drive unbounded quadratic containment checks.
    private const long MaxShellContainmentCandidates = 1_000_000;

    private static readonly Comparison<ShellEntry> _compareShellIndex =
        static (left, right) => left.Index.CompareTo(right.Index);

    private readonly List<LinearRing> _shells;
    private readonly GeometryFactory _factory;
    private readonly List<ShellEntry> _entries;
    private readonly STRtree<ShellEntry> _index;
    private readonly ShellContainmentBudget _budget;
    private readonly List<ShellEntry> _matches = [];
    private readonly ShellMatchCollector _collector = new();
    private Quadtree<ShellEntry>? _promotedIndex;

    public Dictionary<LinearRing, List<LinearRing>> Assignments { get; } =
        new(ReferenceEqualityComparer.Instance);

    public ShellContainmentLookup(List<LinearRing> shells, GeometryFactory factory)
    {
        _shells = shells;
        _factory = factory;
        _entries = new List<ShellEntry>(shells.Count);
        _index = new STRtree<ShellEntry>();
        _budget = new ShellContainmentBudget(MaxShellContainmentCandidates);

        for (var i = 0; i < shells.Count; i++)
        {
            var entry = new ShellEntry(i, shells[i], factory.CreatePolygon(shells[i]));
            _entries.Add(entry);
            _index.Insert(entry.Envelope, entry);
        }

        _index.Build();
    }

    public void AssignHoles(List<LinearRing> holes)
    {
        foreach (var hole in holes)
        {
            AssignHole(hole);
        }
    }

    public void NestSameOrientationShells()
    {
        var shellsToRemove = new HashSet<LinearRing>(ReferenceEqualityComparer.Instance);

        foreach (var candidate in _entries)
        {
            var containingShell = FindContainingShell(candidate);
            if (containingShell == null)
            {
                continue;
            }

            AddAssignment(containingShell, candidate.Ring);
            shellsToRemove.Add(candidate.Ring);
        }

        if (shellsToRemove.Count != 0)
        {
            _shells.RemoveAll(shellsToRemove.Contains);
        }
    }

    private void AssignHole(LinearRing hole)
    {
        // Assign the hole to the smallest shell that covers the whole hole ring. Testing a single
        // interior point is not enough: with concentric rings that point can also fall inside a
        // nested island shell that is smaller than the hole itself.
        var holePolygon = _factory.CreatePolygon(hole);
        var assignedShell = FindSmallestCoveringShell(holePolygon);

        // Slightly malformed input (a hole that crosses its shell boundary) is not covered by any
        // shell; fall back to the smallest shell that covers the hole's interior point.
        if (assignedShell == null)
        {
            assignedShell = FindSmallestCoveringShell(holePolygon.InteriorPoint);
        }

        if (assignedShell == null)
        {
            PromoteHoleToShell(hole, holePolygon);
            return;
        }

        AddAssignment(assignedShell, hole);
    }

    private void PromoteHoleToShell(LinearRing hole, Polygon holePolygon)
    {
        _shells.Add(hole);
        var promotedEntry = new ShellEntry(_entries.Count, hole, holePolygon);
        _entries.Add(promotedEntry);
        _promotedIndex ??= new Quadtree<ShellEntry>();
        _promotedIndex.Insert(promotedEntry.Envelope, promotedEntry);
    }

    private void AddAssignment(LinearRing shell, LinearRing ring)
    {
        if (!Assignments.TryGetValue(shell, out var assignedRings))
        {
            assignedRings = new List<LinearRing>();
            Assignments[shell] = assignedRings;
        }

        assignedRings.Add(ring);
    }

    private List<ShellEntry> Query(Envelope envelope)
    {
        _matches.Clear();
        _collector.Reset(_matches, _budget);
        _index.Query(envelope, _collector);
        _budget.ThrowIfExceeded();

        if (_promotedIndex is null)
        {
            return _matches;
        }

        foreach (var promoted in _promotedIndex.Query(envelope))
        {
            _budget.ConsumeOrThrow();
            _matches.Add(promoted);
        }

        return _matches;
    }

    private LinearRing? FindSmallestCoveringShell(Geometry target)
    {
        var targetEnvelope = target.EnvelopeInternal;
        var best = (Ring: (LinearRing?)null, Area: double.PositiveInfinity, Index: int.MaxValue);

        foreach (var shell in Query(targetEnvelope))
        {
            var isBetterCandidate = shell.Area < best.Area
                || (shell.Area.CompareTo(best.Area) == 0 && shell.Index < best.Index);
            if (isBetterCandidate
                && shell.Envelope.Covers(targetEnvelope)
                && shell.Prepared.Covers(target))
            {
                best = (shell.Ring, shell.Area, shell.Index);
            }
        }

        return best.Ring;
    }

    private LinearRing? FindContainingShell(ShellEntry candidate)
    {
        var candidateCoord = candidate.Ring.Coordinate;
        var candidatePoint = _factory.CreatePoint(candidateCoord);
        var matches = Query(new Envelope(candidateCoord));
        if (matches.Count > 1)
        {
            // Preserve first-shell selection order while checking each covering candidate once.
            matches.Sort(_compareShellIndex);
        }

        foreach (var shell in matches)
        {
            if (shell.Area > candidate.Area
                && shell.Envelope.Covers(candidate.Envelope)
                && shell.Prepared.Covers(candidatePoint)
                && CoversWhole(shell, candidate))
            {
                return shell.Ring;
            }
        }

        return null;
    }

    private static bool CoversWhole(ShellEntry shell, ShellEntry candidate)
    {
        try
        {
            return shell.Prepared.Covers(candidate.Polygon);
        }
        catch (TopologyException)
        {
            // A ring that crosses itself has no inside to compare, so it stays a shell.
            return false;
        }
    }

    private sealed class ShellEntry(int index, LinearRing ring, Polygon polygon)
    {
        private IPreparedGeometry? _prepared;

        public int Index { get; } = index;

        public LinearRing Ring { get; } = ring;

        public Polygon Polygon { get; } = polygon;

        public double Area { get; } = polygon.Area;

        public Envelope Envelope => Polygon.EnvelopeInternal;

        public IPreparedGeometry Prepared => _prepared ??= PreparedGeometryFactory.Prepare(Polygon);
    }

    private sealed class ShellMatchCollector : IItemVisitor<ShellEntry>
    {
        private List<ShellEntry>? _matches;
        private ShellContainmentBudget? _budget;

        public void Reset(List<ShellEntry> matches, ShellContainmentBudget budget)
        {
            _matches = matches;
            _budget = budget;
        }

        public void VisitItem(ShellEntry item)
        {
            if (_budget!.TryConsume())
            {
                _matches!.Add(item);
            }
        }
    }
}
