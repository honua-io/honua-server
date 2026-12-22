// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index;
using NetTopologySuite.Index.Quadtree;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO;

namespace Honua.Protocols.GeoServices;

internal static partial class GeoServicesGeometryConverter
{
    internal const int DefaultMaxCurveVertices = 50_000;

    // A curve-expansion budget above the inclusive maximum is clamped so a caller cannot reintroduce unbounded densification.
    internal const int AbsoluteMaxCurveVertices = 100_000;

    internal readonly record struct FastPointGeometry(
        double X,
        double Y,
        double? Z,
        double? M,
        bool HasZ,
        bool HasM);

    public static GeoServicesGeometry? ConvertWkbToGeoServicesGeometry(
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null,
        bool includeZ = true,
        bool includeM = true)
    {
        if (TryConvertFastPointWkb(wkbGeometry, srid, geometryLimits, includeZ, includeM, out var fastGeometry))
        {
            return fastGeometry;
        }

        if (wkbGeometry == null || wkbGeometry.Length == 0)
            return null;

        var reader = WkbReaderCache.Get();
        Geometry geometry;

        try
        {
            geometry = reader.Read(wkbGeometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }

        if (geometry == null || geometry.IsEmpty)
        {
            return null;
        }

        if (geometryLimits != null)
        {
            geometry = GeometryOutputProcessor.ApplyLimitsInPlace(geometry, geometryLimits) ?? geometry;
        }

        if (!includeZ || !includeM)
        {
            geometry = GeometryOutputProcessor.ApplyDimensionFilterInPlace(geometry, includeZ, includeM);
        }

        if (srid.HasValue)
        {
            geometry.SRID = srid.Value;
        }

        var spatialReference = srid.HasValue && srid.Value > 0
            ? new GeoServicesSpatialReference { Wkid = srid.Value, LatestWkid = srid.Value }
            : null;

        return ConvertGeometryToGeoServicesGeometry(geometry, spatialReference);
    }

    internal static GeoServicesGeometry? ConvertWkbToGeoServicesCentroid(
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null)
    {
        if (wkbGeometry == null || wkbGeometry.Length == 0)
        {
            return null;
        }

        var reader = WkbReaderCache.Get();
        Geometry geometry;

        try
        {
            geometry = reader.Read(wkbGeometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }

        if (geometry is not (Polygon or MultiPolygon) || geometry.IsEmpty)
        {
            return null;
        }

        var centroid = geometry.Centroid;
        if (centroid == null || centroid.IsEmpty)
        {
            return null;
        }

        if (geometryLimits != null &&
            GeometryOutputProcessor.ApplyLimits(centroid, geometryLimits) is Point limitedCentroid)
        {
            centroid = limitedCentroid;
        }

        if (srid.HasValue)
        {
            centroid.SRID = srid.Value;
        }

        return ConvertGeometryToGeoServicesGeometry(centroid, CreateSpatialReference(srid));
    }

    internal static bool TryWriteWkbAsGeoServicesGeometry(
        Utf8JsonWriter writer,
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null,
        bool includeZ = true,
        bool includeM = true)
    {
        if (!TryReadFastPointGeometry(wkbGeometry, geometryLimits, includeZ, includeM, out var point))
        {
            return false;
        }

        WritePointGeometry(writer, point, srid);
        return true;
    }

    internal static int ResolveCurveVertexBudget(int? configuredVertices)
    {
        if (configuredVertices is null or <= 0)
        {
            return DefaultMaxCurveVertices;
        }

        return Math.Min(configuredVertices.Value, AbsoluteMaxCurveVertices);
    }

    internal static int ResolveEditCurveVertexBudget(int? geometryMaxVertices, int? validationMaxVertices)
    {
        var geometryBudget = ResolveCurveVertexBudget(geometryMaxVertices);
        if (validationMaxVertices is null or <= 0)
        {
            return geometryBudget;
        }

        return Math.Min(geometryBudget, validationMaxVertices.Value);
    }

    internal static int ResolveConfiguredCurveVertexBudget(IServiceProvider? services)
        => ResolveCurveVertexBudget(
            services?.GetService<IOptions<LimitsOptions>>()?.Value.Geometry.MaxVerticesPerGeometry);

    internal static int ResolveConfiguredEditCurveVertexBudget(IServiceProvider? services)
    {
        var limits = services?.GetService<IOptions<LimitsOptions>>()?.Value;
        if (limits is null)
        {
            return DefaultMaxCurveVertices;
        }

        return ResolveEditCurveVertexBudget(
            limits.Geometry.MaxVerticesPerGeometry,
            limits.Validation.MaxVertices);
    }

    public static byte[] ConvertGeoServicesGeometryToWkb(
        GeoServicesGeometry geometry,
        int? srid = null,
        int? maxCurveVertices = null)
        => WriteWkb(ConvertGeoServicesGeometryToNts(geometry, srid, maxCurveVertices));

    public static Geometry ConvertGeoServicesGeometryToNts(
        GeoServicesGeometry geometry,
        int? srid = null,
        int? maxCurveVertices = null)
    {
        ArgumentNullException.ThrowIfNull(geometry);

        // True curves (curvePaths/curveRings) are densified into linear paths/rings up front so the
        // rest of the pipeline only ever deals with linear geometry. NTS/WKB cannot represent a true
        // curve, so densification is the storage representation (storage-linearization
        // limitation documented on CurveGeometryConverter). The budget is the caller-supplied
        // configured limit, not a second hard-coded cap below that limit.
        if (HasTrueCurves(geometry))
        {
            geometry = DensifyCurves(geometry, ResolveCurveVertexBudget(maxCurveVertices));
        }

        if (IsEmptyGeometry(geometry))
        {
            throw new ArgumentException(UnsupportedGeometryMessage);
        }

        var targetSrid = srid
            ?? geometry.SpatialReference?.Wkid
            ?? geometry.SpatialReference?.LatestWkid;

        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(targetSrid ?? 0);
        var ntsGeometry = CreateGeometryFromGeoServices(geometry, factory)
            ?? throw new ArgumentException(UnsupportedGeometryMessage);

        ValidateFiniteCoordinates(ntsGeometry);

        if (targetSrid.HasValue)
        {
            ntsGeometry.SRID = targetSrid.Value;
            if (IsGeographicSrid(targetSrid.Value))
            {
                ValidateGeographicCoordinateRange(ntsGeometry, targetSrid.Value);
            }
        }

        return ntsGeometry;
    }

    public static byte[] WriteWkb(Geometry ntsGeometry)
    {
        ArgumentNullException.ThrowIfNull(ntsGeometry);
        ValidateFiniteCoordinates(ntsGeometry);
        if (ntsGeometry.SRID > 0 && IsGeographicSrid(ntsGeometry.SRID))
        {
            ValidateGeographicCoordinateRange(ntsGeometry, ntsGeometry.SRID);
        }

        var (hasZ, hasM) = GetHasZandM(ntsGeometry);
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: ntsGeometry.SRID > 0, emitZ: hasZ, emitM: hasM);
        return writer.Write(ntsGeometry);
    }

    private static Geometry? CreateGeometryFromGeoServices(GeoServicesGeometry geometry, GeometryFactory factory)
    {
        if (geometry.Xmin.HasValue && geometry.Ymin.HasValue &&
            geometry.Xmax.HasValue && geometry.Ymax.HasValue)
        {
            return CreateEnvelopeGeometry(
                factory,
                geometry.Xmin.Value,
                geometry.Ymin.Value,
                geometry.Xmax.Value,
                geometry.Ymax.Value);
        }

        if (geometry.X.HasValue && geometry.Y.HasValue)
        {
            var ordinates = new List<double>(4) { geometry.X.Value, geometry.Y.Value };
            var hasZ = geometry.HasZ || geometry.Z.HasValue;
            var hasM = geometry.HasM || geometry.M.HasValue;

            if (hasZ && geometry.Z.HasValue)
            {
                ordinates.Add(geometry.Z.Value);
            }

            if (hasM && geometry.M.HasValue)
            {
                ordinates.Add(geometry.M.Value);
            }

            return factory.CreatePoint(CreateCoordinate(ordinates.ToArray(), hasZ, hasM));
        }

        if (geometry.Points is not null)
        {
            if (geometry.Points.Length == 0)
            {
                throw new ArgumentException("No valid points found in multipoint geometry");
            }

            var points = geometry.Points
                .Where(point => point is { Length: >= 2 })
                .Select(point => factory.CreatePoint(CreateCoordinate(point, geometry.HasZ, geometry.HasM)))
                .ToArray();

            if (points.Length == 0)
            {
                throw new ArgumentException("No valid points found in multipoint geometry");
            }

            return factory.CreateMultiPoint(points);
        }

        if (geometry.Paths is not null)
        {
            if (geometry.Paths.Length == 0)
            {
                throw new ArgumentException("No valid paths found in linestring geometry");
            }

            var lineStrings = geometry.Paths
                .Select(path => FilterValidPoints(path))
                .Select(path => CreateCoordinates(path, geometry.HasZ, geometry.HasM))
                .Where(coords => coords.Length >= 2)
                .Select(coords => factory.CreateLineString(coords))
                .ToArray();

            if (lineStrings.Length == 0)
            {
                throw new ArgumentException("No valid paths found in linestring geometry");
            }

            return lineStrings.Length == 1 ? lineStrings[0] : factory.CreateMultiLineString(lineStrings);
        }

        if (geometry.Rings is not null)
        {
            if (geometry.Rings.Length == 0)
            {
                throw new ArgumentException("No valid rings found in polygon geometry");
            }

            return CreatePolygonalGeometry(geometry.Rings, factory, geometry.HasZ, geometry.HasM);
        }

        return null;
    }

    private static Geometry CreateEnvelopeGeometry(
        GeometryFactory factory,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
        {
            throw new ArgumentException("Envelope coordinates must be finite.");
        }

        if (IsGeographicSrid(factory.SRID)
            && GeographicEnvelope.TryNormalize(minX, minY, maxX, maxY, out var parts, out _))
        {
            if (parts.CrossesAntimeridian)
            {
                var eastHemisphere = CreateEnvelopePolygon(factory, parts.West, parts.South, 180.0, parts.North);
                var westHemisphere = CreateEnvelopePolygon(factory, -180.0, parts.South, parts.East, parts.North);
                return factory.CreateMultiPolygon([eastHemisphere, westHemisphere]);
            }

            return CreateEnvelopePolygon(factory, parts.West, parts.South, parts.East, parts.North);
        }

        return factory.ToGeometry(new Envelope(minX, maxX, minY, maxY));
    }

    private static Polygon CreateEnvelopePolygon(
        GeometryFactory factory,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        return factory.CreatePolygon(
            [
                new Coordinate(minX, minY),
                new Coordinate(maxX, minY),
                new Coordinate(maxX, maxY),
                new Coordinate(minX, maxY),
                new Coordinate(minX, minY)
            ]);
    }

    private static bool IsGeographicSrid(int srid)
        => SpatialReference.Create(srid).IsGeographic;

    private static void ValidateFiniteCoordinates(Geometry geometry)
    {
        if (!FiniteCoordinateValidator.HasOnlyFiniteCoordinates(geometry))
        {
            throw new ArgumentException("Geometry contains non-finite coordinates.");
        }
    }

    // Rejects geographic geometries with coordinates outside the WGS84/geodetic bounds.
    // PostGIS silently normalizes out-of-range values which masks client bugs and can
    // produce topologically invalid geometries after downstream transformation.
    private static void ValidateGeographicCoordinateRange(Geometry geometry, int srid)
    {
        var outOfRange = geometry.Coordinates.FirstOrDefault(coord =>
            !(coord.X >= -180.0 && coord.X <= 180.0 && coord.Y >= -90.0 && coord.Y <= 90.0));
        if (outOfRange != null)
        {
            throw new ArgumentException(
                $"Coordinate ({outOfRange.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)}, "
                + $"{outOfRange.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)}) "
                + $"is outside the valid range for geographic CRS EPSG:{srid} "
                + "(longitude -180..180, latitude -90..90).");
        }
    }

    private static Coordinate CreateCoordinate(double[] ordinates, bool? hasZ = null, bool? hasM = null)
    {
        if (!double.IsFinite(ordinates[0]) || !double.IsFinite(ordinates[1]))
        {
            throw new ArgumentException("Geometry contains non-finite coordinates.");
        }

        for (var i = 2; i < ordinates.Length && i < 4; i++)
        {
            if (double.IsInfinity(ordinates[i]))
            {
                throw new ArgumentException("Geometry contains non-finite coordinates.");
            }
        }

        if (hasZ == true && hasM == true)
        {
            if (ordinates.Length >= 4)
            {
                return new CoordinateZM(ordinates[0], ordinates[1], ordinates[2], ordinates[3]);
            }

            if (ordinates.Length >= 3)
            {
                return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
            }
        }

        if (hasZ == true && hasM != true)
        {
            if (ordinates.Length >= 3)
            {
                return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
            }

            return new Coordinate(ordinates[0], ordinates[1]);
        }

        if (hasM == true && hasZ != true)
        {
            if (ordinates.Length >= 3)
            {
                return new CoordinateM(ordinates[0], ordinates[1], ordinates[2]);
            }

            return new Coordinate(ordinates[0], ordinates[1]);
        }

        if (ordinates.Length > 3)
        {
            return new CoordinateZM(ordinates[0], ordinates[1], ordinates[2], ordinates[3]);
        }

        if (ordinates.Length > 2)
        {
            return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
        }

        return new Coordinate(ordinates[0], ordinates[1]);
    }

    private static Coordinate[] CreateCoordinates(double[][] points, bool? hasZ = null, bool? hasM = null)
    {
        var coords = new Coordinate[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            coords[i] = CreateCoordinate(points[i], hasZ, hasM);
        }

        return coords;
    }

    // Caps cumulative envelope-overlap candidates across hole assignment and nested-shell detection
    // so stacked or concentric rings cannot drive unbounded quadratic containment checks.
    private const long MaxShellContainmentCandidates = 1_000_000;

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

    private sealed class ShellContainmentLookup(
        STRtree<ShellEntry> shellIndex,
        ShellContainmentBudget budget)
    {
        private readonly List<ShellEntry> _matches = [];
        private readonly ShellMatchCollector _collector = new();
        private Quadtree<ShellEntry>? _promotedIndex;

        public void AddPromoted(ShellEntry entry)
        {
            _promotedIndex ??= new Quadtree<ShellEntry>();
            _promotedIndex.Insert(entry.Envelope, entry);
        }

        public List<ShellEntry> Query(Envelope envelope)
        {
            _matches.Clear();
            _collector.Reset(_matches, budget);
            shellIndex.Query(envelope, _collector);
            budget.ThrowIfExceeded();
            if (_promotedIndex is not null)
            {
                foreach (var promoted in _promotedIndex.Query(envelope))
                {
                    budget.ConsumeOrThrow();
                    _matches.Add(promoted);
                }
            }

            return _matches;
        }

        public LinearRing? FindSmallestCoveringShell(Geometry target)
        {
            var targetEnvelope = target.EnvelopeInternal;
            LinearRing? smallestShell = null;
            var smallestArea = double.PositiveInfinity;
            var smallestIndex = int.MaxValue;

            foreach (var shell in Query(targetEnvelope))
            {
                var isBetterCandidate = shell.Area < smallestArea
                    || (shell.Area.CompareTo(smallestArea) == 0 && shell.Index < smallestIndex);
                if (isBetterCandidate
                    && shell.Envelope.Covers(targetEnvelope)
                    && shell.Prepared.Covers(target))
                {
                    smallestShell = shell.Ring;
                    smallestArea = shell.Area;
                    smallestIndex = shell.Index;
                }
            }

            return smallestShell;
        }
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

    private static readonly Comparison<ShellEntry> _compareShellIndex =
        static (left, right) => left.Index.CompareTo(right.Index);

    private static Geometry CreatePolygonalGeometry(double[][][] rings, GeometryFactory factory, bool? hasZ, bool? hasM)
    {
        var shells = new List<LinearRing>();
        var holes = new List<LinearRing>();
        var validRingCount = 0;

        foreach (var validRing in (rings).Select(ring => FilterValidPoints(ring)))
        {
            if (validRing.Length < 3)
            {
                continue;
            }

            var coords = CreateCoordinates(RingClosure.Close(validRing), hasZ, hasM);
            if (coords.Length < 4)
            {
                continue;
            }

            var linearRing = factory.CreateLinearRing(coords);
            validRingCount++;

            if (Orientation.IsCCW(coords))
            {
                holes.Add(linearRing);
            }
            else
            {
                shells.Add(linearRing);
            }
        }

        if (validRingCount == 0)
        {
            throw new ArgumentException("No valid rings found in polygon geometry");
        }

        if (shells.Count == 0)
        {
            shells.AddRange(holes);
            holes.Clear();
        }

        var holeAssignments = new Dictionary<LinearRing, List<LinearRing>>(ReferenceEqualityComparer.Instance);
        if (holes.Count > 0 || shells.Count > 1)
        {
            var shellEntries = new List<ShellEntry>(shells.Count);
            var shellIndex = new STRtree<ShellEntry>();
            for (var i = 0; i < shells.Count; i++)
            {
                var entry = new ShellEntry(i, shells[i], factory.CreatePolygon(shells[i]));
                shellEntries.Add(entry);
                shellIndex.Insert(entry.Envelope, entry);
            }

            shellIndex.Build();
            var lookup = new ShellContainmentLookup(
                shellIndex,
                new ShellContainmentBudget(MaxShellContainmentCandidates));

            foreach (var hole in holes)
            {
                // Assign the hole to the smallest shell that covers the whole hole ring. Testing a single
                // interior point is not enough: with concentric rings that point can also fall inside a
                // nested island shell that is smaller than the hole itself.
                var holePolygon = factory.CreatePolygon(hole);
                var assignedShell = lookup.FindSmallestCoveringShell(holePolygon);

                // Slightly malformed input (a hole that crosses its shell boundary) is not covered by any
                // shell; fall back to the smallest shell that covers the hole's interior point.
                if (assignedShell == null)
                {
                    var holePoint = holePolygon.InteriorPoint;
                    assignedShell = lookup.FindSmallestCoveringShell(holePoint);
                }

                if (assignedShell == null)
                {
                    shells.Add(hole);
                    var promotedEntry = new ShellEntry(shellEntries.Count, hole, holePolygon);
                    shellEntries.Add(promotedEntry);
                    lookup.AddPromoted(promotedEntry);
                    continue;
                }

                if (!holeAssignments.TryGetValue(assignedShell, out var assignedHoles))
                {
                    assignedHoles = new List<LinearRing>();
                    holeAssignments[assignedShell] = assignedHoles;
                }

                assignedHoles.Add(hole);
            }

            if (holes.Count == 0 && shells.Count > 1)
            {
                var shellsToRemove = new HashSet<LinearRing>(ReferenceEqualityComparer.Instance);

                foreach (var candidate in shellEntries)
                {
                    var candidateCoord = candidate.Ring.Coordinate;
                    var candidatePoint = factory.CreatePoint(candidateCoord);
                    LinearRing? containingShell = null;

                    var matches = lookup.Query(new Envelope(candidateCoord));
                    if (matches.Count > 1)
                    {
                        // Preserve first-shell selection order while checking each covering candidate once.
                        matches.Sort(_compareShellIndex);
                    }

                    foreach (var shell in matches)
                    {
                        if (ReferenceEquals(shell.Ring, candidate.Ring))
                        {
                            continue;
                        }

                        if (shell.Envelope.Contains(candidateCoord) && shell.Prepared.Covers(candidatePoint))
                        {
                            containingShell = shell.Ring;
                            break;
                        }
                    }

                    if (containingShell == null)
                    {
                        continue;
                    }

                    if (!holeAssignments.TryGetValue(containingShell, out var assignedHoles))
                    {
                        assignedHoles = new List<LinearRing>();
                        holeAssignments[containingShell] = assignedHoles;
                    }

                    assignedHoles.Add(candidate.Ring);
                    shellsToRemove.Add(candidate.Ring);
                }

                if (shellsToRemove.Count != 0)
                {
                    shells.RemoveAll(shellsToRemove.Contains);
                }
            }
        }

        var polygons = shells.Select(shell =>
        {
            holeAssignments.TryGetValue(shell, out var assigned);
            return factory.CreatePolygon(shell, assigned?.ToArray() ?? Array.Empty<LinearRing>());
        }).ToArray();

        return polygons.Length == 1 ? polygons[0] : factory.CreateMultiPolygon(polygons);
    }

    private static double[][] FilterValidPoints(double[][]? points)
    {
        if (points == null || points.Length == 0)
        {
            return Array.Empty<double[]>();
        }

        var valid = points.Where(static point => point is { Length: >= 2 }).ToArray();
        return valid.Length == points.Length ? points : valid;
    }

    private static GeoServicesGeometry? ConvertGeometryToGeoServicesGeometry(Geometry geometry, GeoServicesSpatialReference? spatialReference)
    {
        return geometry switch
        {
            Point point => ConvertPoint(point, spatialReference),
            MultiPoint multiPoint => ConvertMultiPoint(multiPoint, spatialReference),
            LineString lineString => ConvertLineString(lineString, spatialReference),
            MultiLineString multiLineString => ConvertMultiLineString(multiLineString, spatialReference),
            Polygon polygon => ConvertPolygon(polygon, spatialReference),
            MultiPolygon multiPolygon => ConvertMultiPolygon(multiPolygon, spatialReference),
            GeometryCollection collection => ConvertGeometryCollection(collection, spatialReference),
            _ => null
        };
    }

    private static GeoServicesGeometry ConvertPoint(Point point, GeoServicesSpatialReference? spatialReference)
    {
        var sequence = point.CoordinateSequence;
        var (hasZ, hasM) = GetHasZandM(point);
        var (z, m) = GetZandM(sequence, 0);

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            X = point.X,
            Y = point.Y,
            Z = z,
            M = m,
            SpatialReference = spatialReference
        };
    }

    private static bool TryConvertFastPointWkb(
        byte[]? wkbGeometry,
        int? srid,
        Honua.Core.Configuration.GeometryLimits? geometryLimits,
        bool includeZ,
        bool includeM,
        out GeoServicesGeometry? geometry)
    {
        geometry = null;
        if (!TryReadFastPointGeometry(wkbGeometry, geometryLimits, includeZ, includeM, out var point))
        {
            return false;
        }

        geometry = new GeoServicesGeometry
        {
            HasZ = point.HasZ,
            HasM = point.HasM,
            X = point.X,
            Y = point.Y,
            Z = point.Z,
            M = point.M,
            SpatialReference = CreateSpatialReference(srid)
        };
        return true;
    }

    internal static bool TryReadFastPointGeometry(
        byte[]? wkbGeometry,
        Honua.Core.Configuration.GeometryLimits? geometryLimits,
        bool includeZ,
        bool includeM,
        out FastPointGeometry point)
    {
        point = default;

        if (wkbGeometry is null || wkbGeometry.Length < 1 + 4 + 16)
        {
            return false;
        }

        var span = wkbGeometry.AsSpan();
        var byteOrder = span[0];
        if (byteOrder is not 0 and not 1)
        {
            return false;
        }

        var littleEndian = byteOrder == 1;
        var rawType = ReadInt32(span.Slice(1, 4), littleEndian);

        var hasSrid = (rawType & 0x20000000) != 0;
        var hasZ = (rawType & unchecked((int)0x80000000)) != 0;
        var hasM = (rawType & 0x40000000) != 0;

        var geometryType = rawType & 0xFFFF;
        if (geometryType >= 3000 && geometryType < 4000)
        {
            hasZ = true;
            hasM = true;
            geometryType -= 3000;
        }
        else if (geometryType >= 2000 && geometryType < 3000)
        {
            hasM = true;
            geometryType -= 2000;
        }
        else if (geometryType >= 1000 && geometryType < 2000)
        {
            hasZ = true;
            geometryType -= 1000;
        }

        if (geometryType != 1)
        {
            return false;
        }

        var offset = 5;
        if (hasSrid)
        {
            if (span.Length < offset + 4)
            {
                return false;
            }

            offset += 4;
        }

        var dimensions = 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0);
        if (span.Length < offset + dimensions * 8)
        {
            return false;
        }

        var x = ReadDouble(span.Slice(offset, 8), littleEndian);
        var y = ReadDouble(span.Slice(offset + 8, 8), littleEndian);
        offset += 16;

        if (double.IsNaN(x) || double.IsNaN(y))
        {
            return false;
        }

        double? z = null;
        if (hasZ)
        {
            var zValue = ReadDouble(span.Slice(offset, 8), littleEndian);
            offset += 8;
            if (!double.IsNaN(zValue))
            {
                z = zValue;
            }
        }

        double? m = null;
        if (hasM)
        {
            var mValue = ReadDouble(span.Slice(offset, 8), littleEndian);
            if (!double.IsNaN(mValue))
            {
                m = mValue;
            }
        }

        if (!includeZ)
        {
            z = null;
        }

        if (!includeM)
        {
            m = null;
        }

        if (geometryLimits?.MaxCoordinatePrecision is >= 0 and var precision)
        {
            x = RoundCoordinate(x, precision);
            y = RoundCoordinate(y, precision);
            if (z.HasValue)
            {
                z = RoundCoordinate(z.Value, precision);
            }

            if (m.HasValue)
            {
                m = RoundCoordinate(m.Value, precision);
            }
        }

        point = new FastPointGeometry(
            x,
            y,
            z,
            m,
            z.HasValue,
            m.HasValue);
        return true;
    }

    private static void WritePointGeometry(Utf8JsonWriter writer, FastPointGeometry point, int? srid)
    {
        writer.WriteStartObject();

        if (point.HasZ)
        {
            writer.WriteBoolean("hasZ", true);
        }

        if (point.HasM)
        {
            writer.WriteBoolean("hasM", true);
        }

        writer.WriteNumber("x", point.X);
        writer.WriteNumber("y", point.Y);

        if (point.Z.HasValue)
        {
            writer.WriteNumber("z", point.Z.Value);
        }

        if (point.M.HasValue)
        {
            writer.WriteNumber("m", point.M.Value);
        }

        if (CreateSpatialReference(srid) is { } spatialReference)
        {
            writer.WriteStartObject("spatialReference");
            writer.WriteNumber("wkid", spatialReference.Wkid!.Value);
            writer.WriteNumber("latestWkid", (spatialReference.LatestWkid ?? spatialReference.Wkid)!.Value);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    internal static GeoServicesSpatialReference? CreateSpatialReference(int? srid)
        => srid.HasValue && srid.Value > 0
            ? new GeoServicesSpatialReference { Wkid = srid.Value, LatestWkid = srid.Value }
            : null;

    private static int ReadInt32(ReadOnlySpan<byte> span, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadInt32LittleEndian(span)
            : BinaryPrimitives.ReadInt32BigEndian(span);

    private static double ReadDouble(ReadOnlySpan<byte> span, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(span)
            : BinaryPrimitives.ReadDoubleBigEndian(span);

    private static double RoundCoordinate(double value, int precision)
        => Math.Round(value, Math.Clamp(precision, 0, 15), MidpointRounding.AwayFromZero);

    private static GeoServicesGeometry ConvertMultiPoint(MultiPoint multiPoint, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiPoint);
        var points = new double[multiPoint.NumGeometries][];
        for (var i = 0; i < multiPoint.NumGeometries; i++)
        {
            var point = (Point)multiPoint.GetGeometryN(i);
            points[i] = BuildCoordinateArray(point.CoordinateSequence, 0, hasZ, hasM);
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Points = points,
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertLineString(LineString lineString, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(lineString);
        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Paths = [BuildLineCoordinates(lineString, hasZ, hasM)],
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertMultiLineString(MultiLineString multiLineString, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiLineString);
        var paths = new double[multiLineString.NumGeometries][][];
        for (var i = 0; i < multiLineString.NumGeometries; i++)
        {
            paths[i] = BuildLineCoordinates((LineString)multiLineString.GetGeometryN(i), hasZ, hasM);
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Paths = paths,
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertPolygon(Polygon polygon, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(polygon);
        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Rings = BuildPolygonRings(polygon, hasZ, hasM),
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertMultiPolygon(MultiPolygon multiPolygon, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiPolygon);
        var rings = new List<double[][]>();
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            var polygon = (Polygon)multiPolygon.GetGeometryN(i);
            rings.AddRange(BuildPolygonRings(polygon, hasZ, hasM));
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Rings = rings.ToArray(),
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry? ConvertGeometryCollection(GeometryCollection collection, GeoServicesSpatialReference? spatialReference)
    {
        var points = new List<Point>();
        var lines = new List<LineString>();
        var polygons = new List<Polygon>();

        for (var i = 0; i < collection.NumGeometries; i++)
        {
            switch (collection.GetGeometryN(i))
            {
                case Point point:
                    points.Add(point);
                    break;
                case LineString lineString:
                    lines.Add(lineString);
                    break;
                case Polygon polygon:
                    polygons.Add(polygon);
                    break;
                case MultiPoint multiPoint:
                    points.AddRange(multiPoint.Geometries.Cast<Point>());
                    break;
                case MultiLineString multiLineString:
                    lines.AddRange(multiLineString.Geometries.Cast<LineString>());
                    break;
                case MultiPolygon multiPolygon:
                    polygons.AddRange(multiPolygon.Geometries.Cast<Polygon>());
                    break;
                default:
                    // Unsupported sub-geometry type; return null to let the caller handle gracefully
                    return null;
            }
        }

        if (polygons.Count > 0 && points.Count == 0 && lines.Count == 0)
        {
            return ConvertMultiPolygon(collection.Factory.CreateMultiPolygon(polygons.ToArray()), spatialReference);
        }

        if (lines.Count > 0 && points.Count == 0 && polygons.Count == 0)
        {
            return ConvertMultiLineString(collection.Factory.CreateMultiLineString(lines.ToArray()), spatialReference);
        }

        if (points.Count > 0 && lines.Count == 0 && polygons.Count == 0)
        {
            return ConvertMultiPoint(collection.Factory.CreateMultiPoint(points.ToArray()), spatialReference);
        }

        // Mixed geometry types cannot be represented in GeoServices JSON; return null
        // so the feature is still returned with its attributes but without geometry
        return null;
    }

    private static double[][][] BuildPolygonRings(Polygon polygon, bool hasZ, bool hasM)
    {
        var rings = new double[1 + polygon.NumInteriorRings][][];
        var count = 0;

        if (polygon.ExteriorRing != null && !polygon.ExteriorRing.IsEmpty)
        {
            rings[count++] = BuildRingCoordinates(polygon.ExteriorRing, clockwise: true, hasZ, hasM);
        }

        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            var interiorRing = polygon.GetInteriorRingN(i);
            if (interiorRing != null && !interiorRing.IsEmpty)
            {
                rings[count++] = BuildRingCoordinates(interiorRing, clockwise: false, hasZ, hasM);
            }
        }

        return count == rings.Length ? rings : rings[..count];
    }

    private static double[][] BuildRingCoordinates(LineString ring, bool clockwise, bool hasZ, bool hasM)
    {
        var coords = BuildLineCoordinates(ring, hasZ, hasM);
        if (coords.Length < 4)
        {
            return coords;
        }

        var isCcw = Orientation.IsCCW(ring.CoordinateSequence);
        if (clockwise == isCcw)
        {
            Array.Reverse(coords);
        }

        return coords;
    }

    private static double[][] BuildLineCoordinates(LineString lineString, bool hasZ, bool hasM)
    {
        var sequence = lineString.CoordinateSequence;
        var coords = new double[sequence.Count][];
        for (var i = 0; i < sequence.Count; i++)
        {
            coords[i] = BuildCoordinateArray(sequence, i, hasZ, hasM);
        }

        return coords;
    }

    private static (double? z, double? m) GetZandM(CoordinateSequence sequence, int index)
    {
        double? z = null;
        double? m = null;

        var zValue = sequence.GetOrdinate(index, Ordinate.Z);
        if (!double.IsNaN(zValue))
        {
            z = zValue;
        }

        var mValue = sequence.GetOrdinate(index, Ordinate.M);
        if (!double.IsNaN(mValue))
        {
            m = mValue;
        }

        return (z, m);
    }

    private static (bool hasZ, bool hasM) GetHasZandM(Geometry geometry)
    {
        return Honua.Infrastructure.Services.GeometryService.DetectZMFromGeometry(geometry);
    }

    private static bool IsEmptyGeometry(GeoServicesGeometry geometry)
    {
        return !geometry.X.HasValue &&
            !geometry.Y.HasValue &&
            !geometry.Xmin.HasValue &&
            !geometry.Ymin.HasValue &&
            !geometry.Xmax.HasValue &&
            !geometry.Ymax.HasValue &&
            geometry.Points is null &&
            geometry.Paths is null &&
            geometry.Rings is null;
    }

    private const string UnsupportedGeometryMessage =
        "Invalid GeoServices JSON geometry format. Supported types: Point (x, y), Polygon (rings), LineString (paths), MultiPoint (points), Envelope (xmin, ymin, xmax, ymax)";

    // Z and M slots follow hasZ and hasM, so a ZM vertex whose Z is NaN keeps that slot and its M is not read back as the elevation.
    private static double[] BuildCoordinateArray(CoordinateSequence sequence, int index, bool hasZ, bool hasM)
    {
        var values = new double[2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0)];
        values[0] = sequence.GetX(index);
        values[1] = sequence.GetY(index);
        if (hasZ)
        {
            values[2] = sequence.GetOrdinate(index, Ordinate.Z);
        }

        if (hasM)
        {
            values[hasZ ? 3 : 2] = sequence.GetOrdinate(index, Ordinate.M);
        }

        return values;
    }

}
