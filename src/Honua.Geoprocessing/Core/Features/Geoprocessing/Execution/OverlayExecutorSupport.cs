// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Operation.Union;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal static class OverlayExecutorSupport
{
    public static async Task<FeatureCollection> ReadLayerAsync(
        StepInputReader inputs,
        string name,
        long maxBytes,
        string? outputRootDirectory = null,
        IJobExecutionContext? executionContext = null,
        CancellationToken cancellationToken = default)
    {
        var uri = inputs.Require(name);
        var guardRequest = BuildLayerGuardRequest(executionContext as ManagedFeatureStreamContext, name, uri);
        BoundedMaterializationGuard.EnsureReceiptWithinBounds(guardRequest);

        if (!FeatureStreamArtifact.TryOpenRead(
                uri,
                out var error,
                out var stream,
                maxBytes,
                outputRootDirectory,
                executionContext))
        {
            throw new TransformInputException($"'{name}' {error}");
        }

        return await BoundedMaterializationGuard.DrainAsync(stream, guardRequest, cancellationToken)
            .ConfigureAwait(false);
    }

    private static BoundedMaterializationRequest BuildLayerGuardRequest(
        ManagedFeatureStreamContext? managed,
        string name,
        string uri)
    {
        var processId = managed is not null
            ? GeoprocessingDispatchHelper.ResolveProcessId(managed.Job.Spec.Parameters) ?? "overlay.layer"
            : "overlay.layer";
        var limits = managed?.StreamingLimits ?? GeoprocessingStreamingLimits.Default;
        var guardOptions = new GeoprocessingExecutorOptions
        {
            MaxBoundedMaterializationFeatures = limits.MaxBoundedMaterializationFeatures,
            MaxBoundedMaterializationBytes = limits.MaxBoundedMaterializationBytes,
        };
        return new BoundedMaterializationRequest
        {
            ProcessId = processId,
            InputLabel = name,
            InputReference = uri,
            Options = guardOptions,
        };
    }

    // A second layer read from another CRS (a layer stream in its storage CRS, inline GeoJSON in
    // WGS 84) is moved into the input's SRID before any geometry is compared or combined.
    public static async Task AlignToInputSridAsync(
        FeatureCollection layer,
        (FeatureCollection Input, CrsMeasurementFrame? MeasurementFrame) target,
        CancellationToken cancellationToken = default)
    {
        var inputSrid = ResolveInputSrid(target.Input);
        if (inputSrid == 0)
        {
            return;
        }

        foreach (var feature in layer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Geometry is not { SRID: > 0 } geometry || geometry.SRID == inputSrid)
            {
                continue;
            }

            if (ManagedReprojectFastPath.IsManagedFastPath(geometry.SRID, inputSrid))
            {
                feature.Geometry = ManagedGeometryReprojection.Reproject(geometry, geometry.SRID, inputSrid);
                continue;
            }

            feature.Geometry = await (target.MeasurementFrame ?? new CrsMeasurementFrame())
                .ReprojectAsync(geometry, inputSrid, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new TransformInputException(
                    $"the second layer is in SRID {geometry.SRID} and the input in SRID {inputSrid}, a pair this step cannot " +
                    "transform in process; reproject one layer to the other's SRID first.");
        }
    }

    private static int ResolveInputSrid(FeatureCollection input)
    {
        var inputSrids = input
            .Select(feature => feature.Geometry)
            .Where(geometry => geometry is { IsEmpty: false, SRID: > 0 })
            .Select(geometry => geometry!.SRID)
            .Distinct()
            .ToList();

        if (inputSrids.Count > 1)
        {
            throw new TransformInputException(
                "the input mixes coordinate systems (SRIDs " + string.Join(", ", inputSrids.Order()) + "); "
                + "reproject it to one CRS first");
        }

        return inputSrids.Count == 1 ? inputSrids[0] : 0;
    }

    public static NtsGeometry? UnionGeometry(FeatureCollection features)
    {
        var geometries = features
            .Select(feature => feature.Geometry)
            .Where(geometry => geometry is not null && !geometry.IsEmpty)
            .Select(geometry => geometry!)
            .ToList();

        return geometries.Count switch
        {
            0 => null,
            1 => geometries[0],
            _ => CascadedPolygonUnionOrCollection(geometries),
        };
    }

    // Polygons that only share an edge or a corner intersect in a line or a point, which is
    // contact, not overlap, so a polygon-on-polygon piece keeps only its areal parts. Lines and
    // points keep every part: two crossing lines genuinely intersect in a point.
    public static NtsGeometry? OverlayIntersection(NtsGeometry geometry, NtsGeometry other)
    {
        var piece = geometry.Intersection(other);
        if (piece is null || piece.IsEmpty)
        {
            return null;
        }

        if (geometry.Dimension != NetTopologySuite.Geometries.Dimension.Surface
            || other.Dimension != NetTopologySuite.Geometries.Dimension.Surface)
        {
            return piece;
        }

        var parts = AtomicParts(piece).ToList();
        var kept = parts.Where(part => part.Dimension == NetTopologySuite.Geometries.Dimension.Surface && !part.IsEmpty).ToList();
        if (kept.Count == 0)
        {
            return null;
        }

        if (kept.Count == parts.Count && piece.OgcGeometryType != NetTopologySuite.Geometries.OgcGeometryType.GeometryCollection)
        {
            return piece;
        }

        var rebuilt = piece.Factory.BuildGeometry(kept);
        rebuilt.SRID = piece.SRID;
        return rebuilt;
    }

    internal static IEnumerable<NtsGeometry> AtomicParts(NtsGeometry geometry)
    {
        if (geometry is not NetTopologySuite.Geometries.GeometryCollection collection)
        {
            yield return geometry;
            yield break;
        }

        for (var i = 0; i < collection.NumGeometries; i++)
        {
            foreach (var part in AtomicParts(collection.GetGeometryN(i)))
            {
                yield return part;
            }
        }
    }

    private static NtsGeometry CascadedPolygonUnionOrCollection(IReadOnlyList<NtsGeometry> geometries)
    {
        // CascadedPolygonUnion only handles (multi)polygons; for mixed/linear/point
        // inputs fall back to the generic UnaryUnionOp which preserves dimension.
        var allPolygonal = geometries.All(geometry => geometry.OgcGeometryType is
            NetTopologySuite.Geometries.OgcGeometryType.Polygon
            or NetTopologySuite.Geometries.OgcGeometryType.MultiPolygon);

        if (allPolygonal)
        {
            return new CascadedPolygonUnion(geometries.ToList()).Union();
        }

        return UnaryUnionOp.Union(geometries.ToList());
    }

    public static AttributesTable CopyAttributes(IFeature source, string? prefix = null)
    {
        var table = new AttributesTable();
        if (source.Attributes is null)
        {
            return table;
        }

        foreach (var name in source.Attributes.GetNames())
        {
            var key = string.IsNullOrEmpty(prefix) ? name : prefix + name;
            Upsert(table, key, source.Attributes.GetOptionalValue(name));
        }

        return table;
    }

    // One overlay field name per source field for the whole operation, prefixing only fields
    // that collide with any input field or an earlier output name so every row shares one schema.
    public static Dictionary<string, string> CollisionPrefixedOverlayNames(
        FeatureCollection overlay,
        FeatureCollection input,
        string prefix)
        => BuildOverlayFieldNames(overlay, input, (prefix, static (name, _) => name));

    // One overlay field name per source field for the whole operation, prefixed and unique across input and overlay fields.
    public static Dictionary<string, string> PrefixedOverlayNames(FeatureCollection overlay, FeatureCollection input, string prefix)
        => BuildOverlayFieldNames(overlay, input, (prefix, static (name, p) => p + name));

    private static Dictionary<string, string> BuildOverlayFieldNames(
        FeatureCollection overlay,
        FeatureCollection input,
        (string Prefix, Func<string, string, string> InitialName) naming)
    {
        var reservedNames = input
            .Where(feature => feature.Attributes is not null)
            .SelectMany(feature => feature.Attributes.GetNames())
            .ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in overlay.Where(feature => feature.Attributes is not null).SelectMany(feature => feature.Attributes.GetNames()))
        {
            if (names.ContainsKey(name))
            {
                continue;
            }

            var key = naming.InitialName(name, naming.Prefix);
            while (!reservedNames.Add(key))
            {
                key = naming.Prefix + key;
            }

            names[name] = key;
        }

        return names;
    }

    public static void AddRenamedAttributes(AttributesTable target, IFeature source, IReadOnlyDictionary<string, string> names)
    {
        if (source.Attributes is null)
        {
            return;
        }

        foreach (var name in source.Attributes.GetNames())
        {
            Upsert(target, names[name], source.Attributes.GetOptionalValue(name));
        }
    }

    public static void Upsert(AttributesTable table, string name, object? value)
    {
        if (table.Exists(name))
        {
            table[name] = value;
        }
        else
        {
            table.Add(name, value);
        }
    }

    public static Feature TableRow(IEnumerable<(string Name, object? Value)> values)
    {
        var table = new AttributesTable();
        foreach (var (name, value) in values)
        {
            Upsert(table, name, value);
        }

        return new Feature(null, table);
    }
}
