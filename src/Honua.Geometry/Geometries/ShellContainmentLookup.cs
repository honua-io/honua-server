// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

internal sealed class ShellContainmentLookup
{
    private static readonly Comparison<ShellEntry> _compareShellIndex =
        static (left, right) => left.Index.CompareTo(right.Index);

    private static readonly Comparison<ShellEntry> _compareShellSize =
        static (left, right) => left.Area.CompareTo(right.Area) is not 0 and var byArea ? byArea : left.Index.CompareTo(right.Index);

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

    public LinearRing? FindSmallestShellCovering(Polygon ring)
        => FindSmallestShell(ring.EnvelopeInternal, shell => _coverage.Covers(shell.Coverage, ring));

    public LinearRing? FindSmallestShellCovering(Coordinate point)
        => FindSmallestShell(new Envelope(point), shell => _coverage.Covers(shell.Coverage, point));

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
        var area = polygon.Area;
        var interiorPoint = polygon.InteriorPoint.Coordinate;
        return FindSmallestShell(
            new Envelope(interiorPoint),
            shell => shell.Area > area && _coverage.Covers(shell.Coverage, interiorPoint));
    }

    private void AssignHole(LinearRing hole)
    {
        // Assign the hole to the smallest shell that covers the whole hole ring. Testing a single
        // interior point is not enough: with concentric rings that point can also fall inside a
        // nested island shell that is smaller than the hole itself.
        var holePolygon = _factory.CreatePolygon(hole);
        // Slightly malformed input (a hole that crosses its shell boundary) is not covered by any
        // shell; fall back to the smallest shell that covers the hole's interior point.
        var assignedShell = FindSmallestShellCovering(holePolygon)
            ?? FindSmallestShellCovering(holePolygon.InteriorPoint.Coordinate);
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

    private LinearRing? FindContainingShell(ShellEntry candidate)
    {
        // The first containing shell in input order wins.
        var matches = Query(new Envelope(candidate.Ring.Coordinate));
        matches.Sort(_compareShellIndex);
        return matches.Find(shell => shell.Area > candidate.Area
            && shell.Envelope.Covers(candidate.Envelope)
            && _coverage.Covers(shell.Coverage, candidate.Polygon))?.Ring;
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
