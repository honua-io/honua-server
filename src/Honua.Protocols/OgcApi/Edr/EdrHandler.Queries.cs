// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

internal sealed partial class EdrHandler
{
    public async Task<IResult> GetPositionAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, PositionQueryParameters) is { } parameterError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters.");
        }

        var resolution = await ResolveAsync(context, collectionId, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var queryError = ValidateOutputFormatAndCrs(context);
        if (queryError is not null)
        {
            return queryError;
        }

        var coords = context.Request.Query["coords"].ToString();
        var parsedPositions = ParsePositions(coords);
        if (!parsedPositions.IsValid)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                parsedPositions.ExceededMaxPositions
                    ? $"Query parameter 'coords' MULTIPOINT may contain at most {MaxPositionPoints} positions."
                    : "Query parameter 'coords' must be a WKT POINT or MULTIPOINT, e.g. coords=POINT(-122.4 37.8) or coords=MULTIPOINT((-122.4 37.8),(-122.3 37.7)).");
        }

        var positions = parsedPositions.Positions;
        var isMultiPoint = parsedPositions.IsMultiPoint;

        // coords are CRS84 lon/lat while RasterInfo.Extent is in the raster's storage CRS, so the
        // gate compares against the CRS84-transformed extent. Every MULTIPOINT member is
        // gated: a partial answer would be indistinguishable from a full one.
        var raster = resolution.Raster;
        var crs84Extent = await ResolveCrs84ExtentAsync(raster, cancellationToken).ConfigureAwait(false);
        if (positions.Any(position => !WithinExtent(crs84Extent, position.Lon, position.Lat)))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Requested position is outside the collection spatial extent.");
        }

        var datetimeError = ValidateDatetime(context, raster, out var temporallyIntersects);
        if (datetimeError is not null)
        {
            return datetimeError;
        }

        var requestedParameterError = ValidateRequestedParameters(context, raster, out var requestedParameters);
        if (requestedParameterError is not null)
        {
            return requestedParameterError;
        }

        if (!temporallyIntersects)
        {
            return Results.NoContent();
        }

        var instant = Iso(ResolveRasterInstant(raster));
        var parameters = BuildParameters(raster, requestedParameters);
        if (!isMultiPoint)
        {
            var (lon, lat) = positions[0];
            var coverage = await SamplePointSeriesAsync(resolution, parameters, lon, lat, cancellationToken).ConfigureAwait(false);

            // The single time instant is carried on the domain via a t-axis serialized as a
            // CoverageJSON time axis (ISO-8601 string values) alongside the numeric x/y axes.
            return CoverageJsonResult(ToCoverageNode(coverage, instant));
        }

        // EDR 1.1 position: a MULTIPOINT answers with a CoverageJSON CoverageCollection holding one
        // PointSeries coverage per requested position, in request order.
        var (positionLease, positionError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "ogc-edr.position", cancellationToken)
            .ConfigureAwait(false);
        if (positionError is not null)
        {
            return positionError;
        }

        using var _positionLeaseScope = positionLease;
        var coverages = new System.Text.Json.Nodes.JsonArray();
        foreach (var (lon, lat) in positions)
        {
            var coverage = await SamplePointSeriesAsync(resolution, parameters, lon, lat, cancellationToken).ConfigureAwait(false);
            coverages.Add(ToCoverageNode(coverage, instant));
        }

        var parametersNode = coverages[0]!["parameters"]!.DeepClone();
        var collection = new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "CoverageCollection",
            ["domainType"] = "PointSeries",
            ["parameters"] = parametersNode,
            ["coverages"] = coverages
        };
        return CoverageJsonResult(collection);
    }

    private async Task<CoverageJson> SamplePointSeriesAsync(
        EdrResolution resolution,
        ImmutableDictionary<string, EdrParameter> parameters,
        double lon,
        double lat,
        CancellationToken cancellationToken)
    {
        var pixel = await _rasterStore
            .IdentifyAsync(resolution.StorageLayerId, resolution.Raster.Id, lon, lat, srid: 4326, rendering: null, cancellationToken)
            .ConfigureAwait(false);

        var ranges = ImmutableDictionary.CreateBuilder<string, CoverageJsonRange>();
        foreach (var parameterName in parameters.Keys)
        {
            var band = BandIndex(parameterName);
            var value = pixel.BandValues.TryGetValue(band, out var raw) ? ToDouble(raw) : null;
            ranges[parameterName] = new CoverageJsonRange
            {
                AxisNames = ImmutableArray.Create("t"),
                Shape = ImmutableArray.Create(1),
                Values = ImmutableArray.Create(value)
            };
        }

        var domain = new CoverageJsonDomain
        {
            DomainType = "PointSeries",
            Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty
                .Add("x", new CoverageJsonAxis { Values = ImmutableArray.Create(lon) })
                .Add("y", new CoverageJsonAxis { Values = ImmutableArray.Create(lat) }),
            Referencing = BuildReferencing()
        };

        return new CoverageJson
        {
            Domain = domain,
            Parameters = parameters,
            Ranges = ranges.ToImmutable()
        };
    }

    public async Task<IResult> GetCubeAsync(HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        if (OgcCommonUtilities.ValidateQueryParameters(context.Request, CubeQueryParameters) is { } cubeParamError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, cubeParamError.Value ?? "Invalid query parameters.");
        }

        var resolution = await ResolveAsync(context, collectionId, cancellationToken).ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            return resolution.Error;
        }

        var queryError = ValidateOutputFormatAndCrs(context);
        if (queryError is not null)
        {
            return queryError;
        }

        if (!TryParseBbox(context.Request.Query["bbox"].ToString(), out var minX, out var minY, out var maxX, out var maxY))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Query parameter 'bbox' must be 'minLon,minLat,maxLon,maxLat'.");
        }

        if (!TryResolveCubeSampleCount(context, out var resolutionCount, out var resolutionError))
        {
            return resolutionError!;
        }
        var raster = resolution.Raster;
        var datetimeError = ValidateDatetime(context, raster, out var temporallyIntersects);
        if (datetimeError is not null)
        {
            return datetimeError;
        }

        var requestedParameterError = ValidateRequestedParameters(context, raster, out var requestedParameters);
        if (requestedParameterError is not null)
        {
            return requestedParameterError;
        }

        if (!temporallyIntersects)
        {
            return Results.NoContent();
        }

        var instant = Iso(ResolveRasterInstant(raster));
        var parameters = BuildParameters(raster, requestedParameters);

        // Sample a bounded regular grid of cell centres inside the bbox using the canonical
        // point-sample pipeline; this returns genuine cube values without decoding raster bytes.
        var (cubeLease, cubeError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "ogc-edr.cube", cancellationToken)
            .ConfigureAwait(false);
        if (cubeError is not null)
        {
            return cubeError;
        }

        using var _cubeLeaseScope = cubeLease;
        var xValues = AxisValues(minX, maxX, resolutionCount);
        var yValues = AxisValues(minY, maxY, resolutionCount);

        var samples = new Dictionary<string, double?[]>(StringComparer.Ordinal);
        foreach (var parameterName in parameters.Keys)
        {
            samples[parameterName] = new double?[xValues.Length * yValues.Length];
        }

        var index = 0;
        for (var yi = 0; yi < yValues.Length; yi++)
        {
            for (var xi = 0; xi < xValues.Length; xi++)
            {
                var pixel = await _rasterStore
                    .IdentifyAsync(resolution.StorageLayerId, raster.Id, xValues[xi], yValues[yi], srid: 4326, rendering: null, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var parameterName in parameters.Keys)
                {
                    var band = BandIndex(parameterName);
                    samples[parameterName][index] = pixel.BandValues.TryGetValue(band, out var raw) ? ToDouble(raw) : null;
                }

                index++;
            }
        }

        var ranges = ImmutableDictionary.CreateBuilder<string, CoverageJsonRange>();
        foreach (var (parameterName, values) in samples)
        {
            ranges[parameterName] = new CoverageJsonRange
            {
                AxisNames = ImmutableArray.Create("y", "x"),
                Shape = ImmutableArray.Create(yValues.Length, xValues.Length),
                Values = values.ToImmutableArray()
            };
        }

        var domain = new CoverageJsonDomain
        {
            DomainType = "Grid",
            Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty
                .Add("x", new CoverageJsonAxis { Values = xValues.ToImmutableArray() })
                .Add("y", new CoverageJsonAxis { Values = yValues.ToImmutableArray() }),
            Referencing = BuildReferencing()
        };

        var coverage = new CoverageJson
        {
            Domain = domain,
            Parameters = parameters,
            Ranges = ranges.ToImmutable()
        };

        return CoverageJsonResult(ToCoverageNode(coverage, instant));
    }
}
