// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

internal sealed class ShellContainmentLookup
{
    private static readonly Comparison<ShellEntry> _compareShellSize =
        static (left, right) => left.Area.CompareTo(right.Area) is not 0 and var byArea ? byArea : left.Index.CompareTo(right.Index);

    private static readonly Comparison<ShellEntry> _compareShellAreaDescending =
        static (left, right) => right.Area.CompareTo(left.Area) is not 0 and var byArea ? byArea : left.Index.CompareTo(right.Index);

    private readonly List<LinearRing> _shells;
    private readonly GeometryFactory _factory;
    private readonly List<ShellEntry> _entries;
    private readonly GrowingEnvelopeIndex<ShellEntry> _index;
    private readonly RingCoverageTester _coverage;
    private readonly ShellMatchCollector _collector;

    public Dictionary<LinearRing, List<LinearRing>> Assignments { get; } =
        new(ReferenceEqualityComparer.Instance);

    public ShellContainmentLookup(List<LinearRing> shells, GeometryFactory factory, RingCoverageTester coverage)
    {
        _shells = shells;
        _factory = factory;
        _coverage = coverage;
        _entries = new List<ShellEntry>(shells.Count);
        _collector = new ShellMatchCollector(coverage);

        for (var i = 0; i < shells.Count; i++)
        {
            _entries.Add(new ShellEntry(i, shells[i], factory.CreatePolygon(shells[i])));
        }

        _index = new GrowingEnvelopeIndex<ShellEntry>(_entries, static entry => entry.Envelope);
    }

    // Some sources wind shells counter-clockwise and holes clockwise. Their largest ring is then marked as a hole
    // and encloses a ring marked as a shell. Returns a lookup over the actual shells, or null for standard winding.
    public static ShellContainmentLookup? CreateForReversedWinding(
        (List<LinearRing> Shells, List<LinearRing> Holes) markedRings,
        GeometryFactory factory,
        RingCoverageTester coverage)
    {
        if (LargestArea(markedRings.Holes) <= LargestArea(markedRings.Shells))
        {
            return null;
        }

        var lookup = new ShellContainmentLookup(markedRings.Holes, factory, coverage);
        return lookup.CoversAnySmallerRing(markedRings.Shells) ? lookup : null;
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
        var parents = FindSameOrientationParents();
        if (parents.Count == 0)
        {
            return;
        }

        // Compute nesting depth from largest to smallest so each parent is measured before its children.
        // Alternate holes (odd depth) and islands (even depth) independently of input ring order.
        var depths = new Dictionary<ShellEntry, int>(_entries.Count, ReferenceEqualityComparer.Instance);
        var sorted = new List<ShellEntry>(_entries);
        sorted.Sort(_compareShellAreaDescending);
        foreach (var entry in sorted)
        {
            depths[entry] = parents.TryGetValue(entry, out var parent) ? depths[parent] + 1 : 0;
        }

        var shellsToRemove = new HashSet<LinearRing>(ReferenceEqualityComparer.Instance);
        foreach (var (candidate, parent) in parents)
        {
            if (depths[candidate] % 2 != 1)
            {
                continue;
            }

            AddAssignment(parent.Ring, candidate.Ring);
            shellsToRemove.Add(candidate.Ring);
        }

        if (shellsToRemove.Count != 0)
        {
            _shells.RemoveAll(shellsToRemove.Contains);
        }
    }

    public LinearRing? FindSmallestShellCovering(Polygon ring)
        => FindSmallestShell(ring.EnvelopeInternal, shell => _coverage.Covers(shell.Coverage, ring));

    private bool CoversAnySmallerRing(IReadOnlyList<LinearRing> candidates)
    {
        foreach (var candidate in candidates)
        {
            var polygon = _factory.CreatePolygon(candidate);
            var area = polygon.Area;
            if (FindSmallestShell(
                    polygon.EnvelopeInternal,
                    shell => shell.Area > area && _coverage.Covers(shell.Coverage, polygon)) is not null)
            {
                return true;
            }
        }

        return false;
    }

    public LinearRing? FindSmallestShellOverlapping(Polygon ring)
    {
        var matches = Query(ring.EnvelopeInternal);
        matches.Sort(_compareShellSize);
        return matches.Find(shell => _coverage.InteriorsOverlap(shell.Coverage, ring))?.Ring;
    }

    // A ring that crosses the shell's boundary counts as covered when its interior point is.
    public LinearRing? FindSmallestLargerShellCovering(LinearRing ring)
    {
        var polygon = _factory.CreatePolygon(ring);
        return FindSmallestLargerShellCovering(polygon.InteriorPoint.Coordinate, polygon.Area);
    }

    private LinearRing? FindSmallestLargerShellCovering(Coordinate point, double minArea)
        => FindSmallestShell(
            new Envelope(point),
            shell => shell.Area > minArea && _coverage.Covers(shell.Coverage, point));

    private static double LargestArea(List<LinearRing> rings)
        => rings.Select(static ring => Area.OfRing(ring.CoordinateSequence)).DefaultIfEmpty().Max();

    private void AssignHole(LinearRing hole)
    {
        // Assign the hole to the smallest shell that covers the whole hole ring. Testing a single
        // interior point is not enough: with concentric rings that point can also fall inside a
        // nested island shell that is smaller than the hole itself.
        var holePolygon = _factory.CreatePolygon(hole);
        // Slightly malformed input (a hole that crosses its shell boundary) is not covered by any
        // shell; fall back to the smallest strictly larger shell that covers the hole's interior
        // point so a smaller shell can never absorb an enclosing outer ring as its hole.
        var assignedShell = FindSmallestShellCovering(holePolygon)
            ?? FindSmallestLargerShellCovering(holePolygon.InteriorPoint.Coordinate, holePolygon.Area);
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
        _index.Add(promotedEntry);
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
        _collector.Matches.Clear();
        _index.Query(envelope, _collector);
        return _collector.Matches;
    }

    private LinearRing? FindSmallestShell(Envelope target, Predicate<ShellEntry> covers)
    {
        var matches = Query(target);
        matches.Sort(_compareShellSize);
        return matches.Find(shell => shell.Envelope.Covers(target) && covers(shell))?.Ring;
    }

    private Dictionary<ShellEntry, ShellEntry> FindSameOrientationParents()
    {
        var parents = new Dictionary<ShellEntry, ShellEntry>(ReferenceEqualityComparer.Instance);
        foreach (var candidate in _entries)
        {
            if (FindSmallestLargerContainingShell(candidate) is { } parent)
            {
                parents[candidate] = parent;
            }
        }

        return parents;
    }

    private ShellEntry? FindSmallestLargerContainingShell(ShellEntry candidate)
    {
        // Always choose the smallest strictly larger covering shell so nesting depth is independent of input order.
        var matches = Query(candidate.Envelope);
        matches.Sort(_compareShellSize);
        return matches.Find(shell => shell.Area > candidate.Area
            && shell.Envelope.Covers(candidate.Envelope)
            && _coverage.Covers(shell.Coverage, candidate.Polygon));
    }

    private sealed class ShellEntry(int index, LinearRing ring, Polygon polygon)
    {
        private IndexedShell? _coverage;

        public int Index { get; } = index;

        public LinearRing Ring { get; } = ring;

        public Polygon Polygon { get; } = polygon;

        public double Area { get; } = polygon.Area;

        public Envelope Envelope => Polygon.EnvelopeInternal;

        public IndexedShell Coverage => _coverage ??= new IndexedShell(Polygon);
    }

    private sealed class ShellMatchCollector(RingCoverageTester coverage) : IEnvelopeIndexVisitor<ShellEntry>
    {
        public List<ShellEntry> Matches { get; } = [];

        public bool EnterGroup()
        {
            coverage.Spend(1);
            return true;
        }

        public void Visit(ShellEntry item)
        {
            coverage.Spend(RingCoverageTester.CandidateShellWork);
            Matches.Add(item);
        }
    }
}
