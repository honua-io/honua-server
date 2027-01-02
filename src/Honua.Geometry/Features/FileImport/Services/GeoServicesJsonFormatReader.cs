// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Domain;
using System.Text.Json;
using Honua.Core.Geometries;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FileImport.Services;

internal static class GeoServicesJsonFormatReader
{
    private const int CopyBufferSize = 64 * 1024;
    private static readonly HashSet<string> _geometryMetadataNames = ["spatialReference", "hasZ", "hasM"];

    // SourceSrid is the coordinate system the import uses; the file's own when null.
    internal readonly record struct ReadOptions(ImportLimits? Limits = null, int? SourceSrid = null);

    private readonly record struct GeometryParseContext(
        GeometryFactory Factory,
        int MaxVertices,
        int MaxRings,
        bool? HasZ,
        bool? HasM)
    {
        public required int SourceSrid { get; init; }
    }

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, new ReadOptions(), cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        ReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var resolved = ResolveLimits(options.Limits);
        using var buffer = await CopyBoundedAsync(stream, resolved.MaxMemoryBytes, cancellationToken).ConfigureAwait(false);

        using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("features", out var features) ||
            features.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var factory = new GeometryFactory(new PrecisionModel(), TryReadWkid(root) ?? 4326);
        var context = new GeometryParseContext(
            factory,
            resolved.MaxVertices,
            resolved.MaxRings,
            TryReadBool(root, "hasZ"),
            TryReadBool(root, "hasM"))
        {
            SourceSrid = options.SourceSrid ?? factory.SRID
        };
        var recordIndex = 0;

        foreach (var element in features.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return UnreadableSourceFeature.AtIndex(ParseFeature(element, context), recordIndex);

            if (++recordIndex % 256 == 0)
            {
                await Task.Yield();
            }
        }
    }

    private static (long MaxMemoryBytes, int MaxVertices, int MaxRings) ResolveLimits(ImportLimits? limits)
    {
        var effective = limits ?? ImportLimits.Default;
        return (
            effective.MaxMemoryBytes > 0 ? effective.MaxMemoryBytes : ImportLimits.Default.MaxMemoryBytes,
            effective.MaxVertices > 0 ? effective.MaxVertices : ImportLimits.Default.MaxVertices,
            effective.MaxRings > 0 ? effective.MaxRings : ImportLimits.Default.MaxRings);
    }

    private static async Task<MemoryStream> CopyBoundedAsync(
        Stream stream,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        if (stream.CanSeek && stream.Length - stream.Position > maxMemoryBytes)
        {
            throw new InvalidDataException(
                $"GeoServices JSON payload exceeds maximum size of {maxMemoryBytes:N0} bytes.");
        }

        var buffer = new MemoryStream();
        var chunk = new byte[CopyBufferSize];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (read > maxMemoryBytes - buffer.Length)
            {
                buffer.Dispose();
                throw new InvalidDataException(
                    $"GeoServices JSON payload exceeds maximum size of {maxMemoryBytes:N0} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return buffer;
    }

    private static IFeature ParseFeature(JsonElement element, GeometryParseContext context)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return UnreadableSourceFeature.Unplaced("the feature is not a JSON object");
        }

        NtsGeometry? geometry = null;
        if (element.TryGetProperty("geometry", out var geometryElement) &&
            geometryElement.ValueKind == JsonValueKind.Object)
        {
            try
            {
                geometry = ParseGeometry(geometryElement, context);
            }
            catch (Exception ex) when (ex is UnreadableGeometryException or RingNestingLimitException)
            {
                return UnreadableSourceFeature.Unplaced(ex.Message);
            }
        }

        var attributes = new AttributesTable();
        if (element.TryGetProperty("attributes", out var attributesElement) &&
            attributesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var attribute in attributesElement.EnumerateObject().Where(a => !attributes.Exists(a.Name)))
            {
                attributes.Add(attribute.Name, GetAttributeValue(attribute.Value));
            }
        }

        return new Feature(geometry, attributes);
    }

    internal static async Task<int?> TryDetectSridAsync(Stream stream, CancellationToken cancellationToken)
        => (await InspectCoordinateSystemAsync(stream, cancellationToken)).DetectedSrid;

    internal static Task<ImportCoordinateSystem> InspectCoordinateSystemAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => InspectCoordinateSystemAsync(stream, ImportLimits.Default, cancellationToken);

    internal static async Task<ImportCoordinateSystem> InspectCoordinateSystemAsync(
        Stream stream,
        ImportLimits? limits,
        CancellationToken cancellationToken)
    {
        var resolved = ResolveLimits(limits);
        using var buffer = await CopyBoundedAsync(stream, resolved.MaxMemoryBytes, cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
            var root = document.RootElement;
            var declared = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("spatialReference", out _);
            return ImportCoordinateSystem.FromDetection(
                TryReadWkid(root), declared ? ImportCrsProvenance.FileMetadata : ImportCrsProvenance.Unknown);
        }
        catch (JsonException)
        {
            return ImportCoordinateSystem.FromDetection(null, ImportCrsProvenance.Unknown);
        }
    }

    private static int? TryReadWkid(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("spatialReference", out var spatialReference) ||
            spatialReference.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (spatialReference.TryGetProperty("latestWkid", out var latestWkid) &&
            latestWkid.ValueKind == JsonValueKind.Number &&
            latestWkid.TryGetInt32(out var latest))
        {
            return NormalizeWkid(latest);
        }

        if (spatialReference.TryGetProperty("wkid", out var wkid) &&
            wkid.ValueKind == JsonValueKind.Number &&
            wkid.TryGetInt32(out var value))
        {
            return NormalizeWkid(value);
        }

        return null;
    }

    private static int NormalizeWkid(int wkid) => SpatialReferenceExtensions.NormalizeWebMercatorSrid(wkid);

    private static NtsGeometry? ParseGeometry(JsonElement geometry, GeometryParseContext context)
    {
        var hasZ = TryReadBool(geometry, "hasZ") ?? context.HasZ;
        var hasM = TryReadBool(geometry, "hasM") ?? context.HasM;

        if (geometry.TryGetProperty("x", out var x) && geometry.TryGetProperty("y", out var y) &&
            TryGetDouble(x, out var px) && TryGetDouble(y, out var py))
        {
            double? pz = geometry.TryGetProperty("z", out var zElement) && TryGetDouble(zElement, out var zValue)
                ? zValue
                : null;
            double? pm = geometry.TryGetProperty("m", out var mElement) && TryGetDouble(mElement, out var mValue)
                ? mValue
                : null;
            return context.Factory.CreatePoint(CreateCoordinate(px, py, pz, pm));
        }

        if (geometry.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.Array)
        {
            var coordinates = ReadCoordinates(points, context.MaxVertices, hasZ, hasM);
            return coordinates.Length == 0 ? null : context.Factory.CreateMultiPointFromCoords(coordinates);
        }

        if (FindPartArray(geometry, "paths", "curvePaths") is { } paths)
        {
            var lines = ReadPartsAsLineStrings(paths, context.Factory, context.MaxVertices, hasZ, hasM);
            return lines.Length switch
            {
                0 => null,
                1 => lines[0],
                _ => context.Factory.CreateMultiLineString(lines)
            };
        }

        if (FindPartArray(geometry, "rings", "curveRings") is { } rings)
        {
            var ringContext = context with { HasZ = hasZ, HasM = hasM };
            return ParsePolygon(rings, ringContext);
        }

        return IsEmptyGeometry(geometry)
            ? null
            : throw new UnreadableGeometryException("the geometry has no readable point, points, paths or rings");
    }

    // An empty GeoServices geometry is {} or a point whose x is null or "NaN".
    private static bool IsEmptyGeometry(JsonElement geometry)
        => geometry.EnumerateObject().All(static property => _geometryMetadataNames.Contains(property.Name))
            || (geometry.TryGetProperty("x", out var x) && IsEmptyOrdinate(x));

    private static bool IsEmptyOrdinate(JsonElement ordinate)
        => ordinate.ValueKind == JsonValueKind.Null
            || (ordinate.ValueKind == JsonValueKind.String && ordinate.GetString() == "NaN");

    private static JsonElement? FindPartArray(JsonElement geometry, string linearName, string trueCurveName)
        => FindArray(geometry, linearName) ?? FindArray(geometry, trueCurveName);

    private static JsonElement? FindArray(JsonElement geometry, string name)
        => geometry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value : null;

    private static NtsGeometry? ParsePolygon(JsonElement rings, GeometryParseContext context)
    {
        var factory = context.Factory;
        var linearRings = ReadPolygonRings(rings, context);
        return linearRings.Count == 0
            ? null
            : RingOrientationNormalizer.Normalize(
                AntimeridianRingAssembly.Assemble(linearRings, context.SourceSrid, read => AssemblePolygons(read, factory)), wantExteriorCcw: true);
    }

    private static NtsGeometry AssemblePolygons(IReadOnlyList<LinearRing> rings, GeometryFactory factory)
    {
        var polygons = ClassifyPolygonRings(rings, factory)
            .Select(entry => factory.CreatePolygon(
                entry.Shell,
                entry.Holes.Count == 0 ? Array.Empty<LinearRing>() : [.. entry.Holes]))
            .ToArray();

        return polygons.Length == 1 ? polygons[0] : factory.CreateMultiPolygon(polygons);
    }

    internal static IReadOnlyList<(LinearRing Shell, IReadOnlyList<LinearRing> Holes)> ClassifyPolygonRings(
        IReadOnlyList<LinearRing> rings,
        GeometryFactory factory)
    {
        if (rings.Count == 0)
        {
            return [];
        }

        var holes = rings.Where(static ring => Orientation.IsCCW(ring.CoordinateSequence)).ToList();
        var shells = rings.Where(static ring => !Orientation.IsCCW(ring.CoordinateSequence)).ToList();
        if (shells.Count == 0)
        {
            shells.AddRange(holes);
            holes.Clear();
        }

        var coverage = new RingCoverageTester(RingCoverageTester.DefaultWorkLimit);
        var reversedLookup = ShellContainmentLookup.CreateForReversedWinding((shells, holes), factory, coverage);
        if (reversedLookup is not null)
        {
            (shells, holes) = (holes, shells);
        }

        var lookup = reversedLookup ?? new ShellContainmentLookup(shells, factory, coverage);
        var holesAreMarked = holes.Count > 0;
        lookup.AssignHoles(holes);
        // Equal rings share their holes.
        var holeAssignments = new Dictionary<LinearRing, List<LinearRing>>(lookup.Assignments);
        if (!holesAreMarked && shells.Count > 1)
        {
            AssignSameWindingHoles(shells, holeAssignments, lookup);
        }

        return shells.Select(shell =>
        {
            holeAssignments.TryGetValue(shell, out var assigned);
            return (shell, (IReadOnlyList<LinearRing>)(assigned ?? []));
        }).ToArray();
    }

    private static List<LinearRing> ReadPolygonRings(
        JsonElement rings,
        GeometryParseContext context)
    {
        var linearRings = new List<LinearRing>();
        var totalRings = 0;
        var totalVertices = 0;

        foreach (var ringElement in rings.EnumerateArray())
        {
            if (ringElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("GeoServices JSON polygon ring must be an array of coordinates.");
            }

            if (++totalRings > context.MaxRings)
            {
                throw new InvalidDataException($"Polygon ring count exceeds the maximum of {context.MaxRings:N0}.");
            }

            var coordinates = ReadCoordinates(ringElement, context.MaxVertices - totalVertices, context.HasZ, context.HasM);
            totalVertices += coordinates.Length;
            if (coordinates.Length < 3)
            {
                continue;
            }

            var closed = EnsureClosed(coordinates);
            if (closed.Length < 4)
            {
                continue;
            }

            linearRings.Add(context.Factory.CreateLinearRing(closed));
        }

        return linearRings;
    }

    private static void AssignSameWindingHoles(
        List<LinearRing> shells,
        Dictionary<LinearRing, List<LinearRing>> holeAssignments,
        ShellContainmentLookup lookup)
    {
        var parents = FindParents(shells, lookup);
        var depths = NestingDepths(shells, parents);
        var holes = new HashSet<LinearRing>();

        // Alternate holes and islands by containment depth, independent of ring order.
        foreach (var (candidate, parent) in parents.Where(pair => depths[pair.Key] % 2 == 1))
        {
            if (!holeAssignments.TryGetValue(parent, out var assignedHoles))
            {
                assignedHoles = new List<LinearRing>();
                holeAssignments[parent] = assignedHoles;
            }

            assignedHoles.Add(candidate);
            holes.Add(candidate);
        }

        shells.RemoveAll(holes.Contains);
    }

    private static Dictionary<LinearRing, LinearRing> FindParents(List<LinearRing> shells, ShellContainmentLookup lookup)
    {
        var parents = new Dictionary<LinearRing, LinearRing>();
        foreach (var candidate in shells)
        {
            if (lookup.FindSmallestLargerShellCovering(candidate) is { } parent)
            {
                parents[candidate] = parent;
            }
        }

        return parents;
    }

    // A parent is always larger than its child, so it is measured first.
    private static Dictionary<LinearRing, int> NestingDepths(
        List<LinearRing> shells,
        Dictionary<LinearRing, LinearRing> parents)
    {
        var depths = new Dictionary<LinearRing, int>();
        foreach (var ring in shells.OrderByDescending(static ring => ring.Factory.CreatePolygon(ring).Area))
        {
            depths[ring] = parents.TryGetValue(ring, out var parent) ? depths[parent] + 1 : 0;
        }

        return depths;
    }

    private static LineString[] ReadPartsAsLineStrings(
        JsonElement parts,
        GeometryFactory factory,
        int maxVertices,
        bool? hasZ,
        bool? hasM)
    {
        var lines = new List<LineString>();
        var totalVertices = 0;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("GeoServices JSON polyline path must be an array of coordinates.");
            }

            var coordinates = ReadCoordinates(part, maxVertices - totalVertices, hasZ, hasM);
            totalVertices += coordinates.Length;
            if (coordinates.Length >= 2)
            {
                lines.Add(factory.CreateLineString(coordinates));
            }
        }

        return lines.ToArray();
    }

    private static Coordinate[] ReadCoordinates(JsonElement coordinateArray, int maxVertices, bool? hasZ, bool? hasM)
    {
        var layout = new OrdinateLayout { HasZ = hasZ, HasM = hasM };
        if (coordinateArray.EnumerateArray().Any(static element => element.ValueKind == JsonValueKind.Object))
        {
            return ReadTrueCurveCoordinates(coordinateArray, maxVertices, layout);
        }

        var coordinates = new List<Coordinate>();
        foreach (var pair in coordinateArray.EnumerateArray())
        {
            var vertex = ReadVertex(pair, layout);
            if (coordinates.Count >= maxVertices)
            {
                throw new InvalidDataException("Geometry vertex count exceeds the maximum allowed.");
            }

            coordinates.Add(vertex);
        }

        return coordinates.ToArray();
    }

    private static Coordinate ReadVertex(JsonElement pair, OrdinateLayout layout)
    {
        if (pair.ValueKind != JsonValueKind.Array)
        {
            throw new UnreadableGeometryException("a coordinate vertex is not an array of coordinates");
        }

        var ordinates = pair.EnumerateArray();
        if (!ordinates.MoveNext() || !TryGetDouble(ordinates.Current, out var cx) ||
            !ordinates.MoveNext() || !TryGetDouble(ordinates.Current, out var cy))
        {
            throw new UnreadableGeometryException("a coordinate vertex does not have two finite numeric ordinates");
        }

        var (z, m) = ReadOptionalOrdinates(ordinates, layout);
        return CreateCoordinate(cx, cy, z, m);
    }

    private static (double? Z, double? M) ReadOptionalOrdinates(
        JsonElement.ArrayEnumerator ordinates,
        OrdinateLayout layout)
    {
        if (!ordinates.MoveNext())
        {
            return (null, null);
        }

        var thirdElement = ordinates.Current;
        if (ordinates.MoveNext())
        {
            double? z = TryGetDouble(thirdElement, out var vz) ? vz : null;
            double? m = TryGetDouble(ordinates.Current, out var vm) ? vm : null;
            return (z, m);
        }

        if (!TryGetDouble(thirdElement, out var v3))
        {
            return (null, null);
        }

        return layout.ThirdIsMeasure ? (null, v3) : (v3, null);
    }

    private static Coordinate[] ReadTrueCurveCoordinates(JsonElement part, int maxVertices, OrdinateLayout layout)
    {
        double[][] densified;
        try
        {
            densified = CurveGeometryConverter.Densify(part.EnumerateArray().ToArray(), Math.Max(0, maxVertices));
        }
        catch (ArgumentException ex)
        {
            throw new UnreadableGeometryException($"the true curve cannot be densified: {ex.Message}");
        }

        return densified.Select(vertex => CreateCoordinate(vertex, layout)).ToArray();
    }

    private static Coordinate CreateCoordinate(double[] ordinates, OrdinateLayout layout)
        => ordinates.Length switch
        {
            2 => new Coordinate(ordinates[0], ordinates[1]),
            3 when layout.ThirdIsMeasure => CreateCoordinate(ordinates[0], ordinates[1], null, ordinates[2]),
            3 => CreateCoordinate(ordinates[0], ordinates[1], ordinates[2], null),
            _ => CreateCoordinate(ordinates[0], ordinates[1], ordinates[2], ordinates[3])
        };

    private readonly record struct OrdinateLayout
    {
        public bool? HasZ { get; init; }

        public bool? HasM { get; init; }

        public bool ThirdIsMeasure => HasM == true && HasZ != true;
    }

    private static Coordinate CreateCoordinate(double x, double y, double? z, double? m)
        => (z, m) switch
        {
            (double zv, double mv) => new CoordinateZM(x, y, zv, mv),
            (double zv, null) => new CoordinateZ(x, y, zv),
            (null, double mv) => new CoordinateM(x, y, mv),
            _ => new Coordinate(x, y)
        };

    private static bool? TryReadBool(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var property))
        {
            if (property.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (property.ValueKind == JsonValueKind.False)
            {
                return false;
            }
        }

        return null;
    }

    private static Coordinate[] EnsureClosed(Coordinate[] coordinates)
    {
        if (coordinates.Length > 0 && !coordinates[0].Equals2D(coordinates[^1]))
        {
            var closed = new Coordinate[coordinates.Length + 1];
            Array.Copy(coordinates, closed, coordinates.Length);
            closed[^1] = coordinates[0].Copy();
            return closed;
        }

        return coordinates;
    }

    private static bool TryGetDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetDouble(out value) && double.IsFinite(value))
            {
                return true;
            }

            throw new UnreadableGeometryException("a coordinate is outside the range of a double-precision number");
        }

        value = 0;
        return false;
    }

    private static object? GetAttributeValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => GetNumberValue(element),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.GetRawText()
        };
    }

    private static object GetNumberValue(JsonElement element)
    {
        if (element.TryGetInt64(out var longValue))
        {
            return longValue;
        }

        var text = element.GetRawText();
        return element.TryGetDouble(out var number) && ExactNumberText.SurvivesDouble(text, number)
            ? number
            : text;
    }
}
