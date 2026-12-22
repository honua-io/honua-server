// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class ManagedBufferAggregateExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options,
    CrsMeasurementFrame? measurementFrame = null)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "analytics.buffer-aggregate-managed";
    internal const string CountAttribute = "COUNT";
    private const double MetersPerMeter = 1.0;

    private readonly CrsMeasurementFrame _measurementFrame = measurementFrame ?? new CrsMeasurementFrame();

    protected override string ProcessId => HandledProcessId;

    protected override async Task<List<IFeature>> ApplyAsync(
        FeatureCollection source,
        StepInputReader inputs,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        var declaredSrid = ReadSourceSrid(inputs);
        EnsureNoMixedInputSrids(source);
        var sourceSrid = declaredSrid ?? ResolveInputSrid(source, inputs.ReadDistance(), inputs.ReadUnitFactor());
        var sourceUnits = sourceSrid is { } srid
            ? await _measurementFrame.ResolveUnitsAsync(srid, cancellationToken).ConfigureAwait(false)
            : null;
        return Buffer(source, new BufferFrame { Inputs = inputs, DeclaredSrid = declaredSrid, SourceSrid = sourceSrid, SourceUnits = sourceUnits }, cancellationToken);
    }

    private static List<IFeature> Buffer(
        FeatureCollection source,
        BufferFrame frame,
        CancellationToken cancellationToken)
    {
        var inputs = frame.Inputs;
        var declaredSrid = frame.DeclaredSrid;
        var distance = inputs.ReadDistance();
        var distanceMeters = distance * inputs.ReadUnitFactor();
        var useGeodesicBuffer = ShouldUseGeodesicBuffer(frame, distance);
        var effectiveDistance = useGeodesicBuffer || frame.SourceUnits is not { IsGeographic: false } projectedUnits
            ? distanceMeters
            : distanceMeters / projectedUnits.MetersPerUnit;
        if (useGeodesicBuffer)
        {
            EnsureGeodesicDistanceInRange(effectiveDistance);
        }

        var mode = useGeodesicBuffer ? BufferMode.Geodesic : BufferMode.Planar;
        var buffer = SelectBuffer(new BufferPlan(mode, frame.SourceSrid, effectiveDistance), cancellationToken);
        var dissolve = inputs.ReadBoolDefaultTrue("dissolve");
        var groupByFields = ReadGroupByFields(inputs);

        var buffered = new List<BufferedInput>(source.Count);
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                continue;
            }

            var bufferedGeometry = buffer(geometry);
            if (bufferedGeometry is null || bufferedGeometry.IsEmpty)
            {
                continue;
            }

            if (declaredSrid is { } declared)
            {
                bufferedGeometry.SRID = declared;
            }

            buffered.Add(new BufferedInput(feature, bufferedGeometry, StatisticsSupport.GroupKey(feature, groupByFields)));
        }

        if (!dissolve)
        {
            var output = new List<IFeature>(buffered.Count);
            foreach (var entry in buffered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Add(BuildPerFeature(entry));
            }

            return output;
        }

        var grouped = new Dictionary<string, GroupAccumulator>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var entry in buffered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!grouped.TryGetValue(entry.GroupKey, out var accumulator))
            {
                accumulator = new GroupAccumulator(entry.SourceFeature, groupByFields);
                grouped[entry.GroupKey] = accumulator;
                groupOrder.Add(entry.GroupKey);
            }

            accumulator.Add(entry.Geometry);
        }

        var dissolved = new List<IFeature>(groupOrder.Count);
        foreach (var key in groupOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            dissolved.Add(grouped[key].Build());
        }

        return dissolved;
    }

    private static Feature BuildPerFeature(BufferedInput entry)
    {
        var merged = new AttributesTable();
        if (entry.SourceFeature.Attributes is not null)
        {
            foreach (var name in entry.SourceFeature.Attributes.GetNames())
            {
                if (string.Equals(name, CountAttribute, StringComparison.Ordinal))
                {
                    continue;
                }

                merged.Add(name, entry.SourceFeature.Attributes.GetOptionalValue(name));
            }
        }

        merged.Add(CountAttribute, 1L);
        return new Feature(entry.Geometry, merged);
    }

    private static Func<NtsGeometry, NtsGeometry> SelectBuffer(BufferPlan plan, CancellationToken cancellationToken)
    {
        if (plan.Mode == BufferMode.Planar)
        {
            return geometry => geometry.Buffer(plan.Distance);
        }

        if (plan.Srid is { } srid && IsWebMercator(srid))
        {
            return geometry => ManagedGeometryReprojection.Reproject(
                GeodesicGeometryOperations.BufferGeodesic(
                    ManagedGeometryReprojection.Reproject(geometry, srid, GeometryReprojector.GeodeticSrid),
                    plan.Distance,
                    cancellationToken),
                GeometryReprojector.GeodeticSrid,
                srid);
        }

        return geometry => GeodesicGeometryOperations.BufferGeodesic(geometry, plan.Distance, cancellationToken);
    }

    private static void EnsureGeodesicDistanceInRange(double distanceMeters)
    {
        var limit = GeodesicGeometryOperations.MaxGeodesicBufferMeters;
        if (!double.IsFinite(distanceMeters) || distanceMeters <= 0d || distanceMeters > limit)
        {
            throw new TransformInputException(
                $"invalid input 'distance'; geodesic buffer distance exceeds maximum supported physical limit ({limit.ToString("0", CultureInfo.InvariantCulture)} meters)");
        }
    }

    private static bool IsWebMercator(int srid)
        => Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    private static bool ShouldUseGeodesicBuffer(BufferFrame frame, double distance)
    {
        if (distance <= 0d)
        {
            return false;
        }

        var isGroundFrameSource = frame.SourceUnits is { IsGeographic: true } or { IsWebMercator: true };
        if (!frame.Inputs.ReadBoolDefaultFalse("geodesic"))
        {
            return isGroundFrameSource;
        }

        if (frame.SourceUnits is not null && !isGroundFrameSource)
        {
            throw new TransformInputException(
                $"'geodesic' buffering needs longitude/latitude or Web Mercator input, but the input CRS EPSG:{frame.SourceSrid} is projected; "
                + "omit 'geodesic' to buffer in that CRS's linear unit");
        }

        return true;
    }

    private static void EnsureNoMixedInputSrids(FeatureCollection source)
    {
        var positiveSrids = source
            .Select(feature => feature.Geometry)
            .Where(geometry => geometry is { IsEmpty: false, SRID: > 0 })
            .Select(geometry => geometry!.SRID)
            .Distinct()
            .ToList();

        if (positiveSrids.Count > 1)
        {
            throw new TransformInputException(
                "the input mixes coordinate systems (SRIDs " + string.Join(", ", positiveSrids.Order()) + "); "
                + "reproject it to one CRS first");
        }
    }

    // Without 'sourceCrs' the input's own frame decides the units; an unlabelled input is only
    // buffered when the distance is already in metres, the one unit that needs no CRS to apply.
    private static int? ResolveInputSrid(FeatureCollection source, double distance, double unitFactor)
    {
        var inputSrids = source
            .Select(feature => feature.Geometry)
            .Where(geometry => geometry is { IsEmpty: false })
            .Select(geometry => geometry!.SRID)
            .Distinct()
            .ToList();

        if (inputSrids.Count > 1)
        {
            throw new TransformInputException(
                "the input mixes coordinate systems (SRIDs " + string.Join(", ", inputSrids.Order()) + "); "
                + "reproject it to one CRS first");
        }

        if (inputSrids is [> 0 and var inputSrid])
        {
            return inputSrid;
        }

        if (inputSrids.Count == 1 && distance > 0d && Math.Abs(unitFactor - MetersPerMeter) > double.Epsilon)
        {
            throw new TransformInputException(
                "the input has no known coordinate system, so a distance in feet, kilometers or miles cannot be applied; "
                + "set 'sourceCrs' to the input's EPSG code or give the distance in meters");
        }

        return null;
    }

    private static int? ReadSourceSrid(StepInputReader inputs)
    {
        if (!inputs.TryGet("sourceCrs", out var rawCrs) || string.IsNullOrWhiteSpace(rawCrs))
        {
            return null;
        }

        return TryResolveSrid(rawCrs!, out var srid)
            ? srid
            : throw new TransformInputException(
                $"'sourceCrs' value '{rawCrs}' is not a recognized SRID or EPSG identifier");
    }

    // Accepts a bare positive EPSG code ("4326"), standard EPSG identifiers/URIs, or CRS84 URIs.
    private static bool TryResolveSrid(string value, out int srid)
    {
        var trimmed = value.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out srid))
        {
            return srid > 0;
        }

        if (trimmed.Equals("CRS84", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("urn:ogc:def:crs:OGC:1.3:CRS84", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("http://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase))
        {
            srid = 4326;
            return true;
        }

        string[] knownPrefixes =
        [
            "EPSG:",
            "urn:ogc:def:crs:EPSG::",
            "http://www.opengis.net/def/crs/EPSG/0/",
            "https://www.opengis.net/def/crs/EPSG/0/",
        ];
        foreach (var prefix in knownPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(trimmed[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out srid)
                    && srid > 0;
            }
        }

        srid = 0;
        return false;
    }

    private static List<string> ReadGroupByFields(StepInputReader inputs)
    {
        if (!inputs.TryGet("groupByFields", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var fields = new List<string>();
        foreach (var token in raw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            fields.Add(token);
        }

        return fields;
    }

    private sealed record BufferFrame
    {
        public required StepInputReader Inputs { get; init; }

        public required int? DeclaredSrid { get; init; }

        public required int? SourceSrid { get; init; }

        public required CrsUnits? SourceUnits { get; init; }
    }

    private enum BufferMode
    {
        Planar,
        Geodesic,
    }

    private readonly record struct BufferPlan(BufferMode Mode, int? Srid, double Distance);

    private readonly record struct BufferedInput(IFeature SourceFeature, NtsGeometry Geometry, string GroupKey);

    private sealed class GroupAccumulator
    {
        private readonly IFeature _firstFeature;
        private readonly List<string> _groupByFields;
        private readonly List<NtsGeometry> _geometries = new();

        public GroupAccumulator(IFeature firstFeature, List<string> groupByFields)
        {
            _firstFeature = firstFeature;
            _groupByFields = groupByFields;
        }

        public void Add(NtsGeometry geometry) => _geometries.Add(geometry);

        public Feature Build()
        {
            var unioned = _geometries.Count == 1
                ? _geometries[0]
                : CascadedPolygonUnion.Union(_geometries);

            var attributes = new AttributesTable();
            if (_groupByFields.Count > 0 && _firstFeature.Attributes is not null)
            {
                foreach (var field in _groupByFields)
                {
                    object? value = _firstFeature.Attributes.Exists(field)
                        ? _firstFeature.Attributes.GetOptionalValue(field)
                        : null;
                    OverlayExecutorSupport.Upsert(attributes, field, value);
                }
            }

            OverlayExecutorSupport.Upsert(attributes, CountAttribute, (long)_geometries.Count);
            return new Feature(unioned, attributes);
        }
    }
}
