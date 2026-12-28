// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Shared;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private static bool TryResolveCoverageQuery(
        IQueryCollection query,
        RasterInfo raster,
        IReadOnlyList<ZarrAxis> additionalAxes,
        RasterFormat outputFormat,
        IReadOnlySet<int> supportedSrids,
        out RasterQuery rasterQuery,
        out RasterExtent? sliceBounds,
        out CoverageTrim? trim,
        out IReadOnlyList<ZarrPointSliceSelection> sliceSelections,
        out WcsParameterError error)
    {
        rasterQuery = new RasterQuery
        {
            OutputFormat = outputFormat
        };
        sliceBounds = null;
        trim = null;
        sliceSelections = [];
        error = default;

        if (!TryResolveRequestCrs(query, raster, supportedSrids, out var subsettingCrs, out var outputSrid, out error))
        {
            return false;
        }

        rasterQuery = rasterQuery with { OutputSrid = outputSrid };

        // SUBSET carries spatial trims (x/y axes), temporal slices (phenomenonTime),
        // and — for multidimensional coverages — additional named dimension axes
        // (e.g. a vertical/elevation axis). Temporal subsets are validated separately
        // against the coverage acquisition time; additional dimension axes are parsed
        // and validated here before spatial parsing so that a well-formed
        // slice on an axis the coverage does not carry surfaces a precise
        // InvalidAxisLabel, and a malformed one surfaces InvalidSubsetting.
        var allSubsetValues = GetQueryValues(query, Wcs20Utilities.Parameters.Subset);
        if (!TryValidateAdditionalDimensionSubsets(
                allSubsetValues,
                raster,
                additionalAxes,
                out sliceSelections,
                out error))
        {
            return false;
        }

        var spatialSubsetValues = FilterSpatialSubsets(allSubsetValues, sliceSelections);
        var bbox = GetQueryValue(query, Wcs20Utilities.Parameters.BBox);
        if (spatialSubsetValues.Count > 0 && !string.IsNullOrWhiteSpace(bbox))
        {
            error = new WcsParameterError(
                Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                "Use either SUBSET or BBOX, not both.",
                Wcs20Utilities.Parameters.Subset);
            return false;
        }

        if (spatialSubsetValues.Count > 0 || !string.IsNullOrWhiteSpace(bbox))
        {
            var bySubset = spatialSubsetValues.Count > 0;
            Envelope envelope;
            var parsed = bySubset
                ? TryParseSubsetEnvelope(spatialSubsetValues, raster, subsettingCrs, out envelope, out error)
                : TryParseBboxEnvelope(bbox!, subsettingCrs, out envelope, out error);
            if (!parsed)
            {
                return false;
            }

            if (TrimMissesCoverage(raster, subsettingCrs, envelope))
            {
                error = CreateTrimMissesCoverageError(query);
                return false;
            }

            rasterQuery = rasterQuery with
            {
                ClipRegion = CreateClipRegion(envelope, subsettingCrs.Srid) with { WholeCells = true }
            };
            sliceBounds = CreateRasterExtent(envelope, subsettingCrs.Srid);
            trim = new CoverageTrim(envelope, subsettingCrs);
        }

        if (!TryResolveRangeSubset(query, raster, out var bands, out error))
        {
            return false;
        }

        if (bands is { Length: > 0 })
        {
            rasterQuery = rasterQuery with { Bands = bands };
        }

        if (!TryResolveInterpolation(query, out var resampling, out error))
        {
            return false;
        }

        if (resampling.HasValue)
        {
            rasterQuery = rasterQuery with { ResamplingAlgorithm = resampling.Value };
        }

        return true;
    }

    // WCS 2.0 Interpolation extension: INTERPOLATION selects the resampling method
    // used when the coverage is scaled/reprojected. Accepts the OGC interpolation
    // method URIs, their trailing tokens, and common aliases, mapping each to the
    // shared raster ResamplingAlgorithm. Unknown methods are rejected with the
    // dedicated InterpolationMethodNotSupported exception code.
    private static bool TryResolveInterpolation(
        IQueryCollection query,
        out ResamplingAlgorithm? resampling,
        out WcsParameterError error)
    {
        resampling = null;
        error = default;

        var raw = GetQueryValue(query, Wcs20Utilities.Parameters.Interpolation);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var normalized = raw.Trim();
        var lastSlash = normalized.LastIndexOf('/');
        var token = lastSlash >= 0 && lastSlash < normalized.Length - 1
            ? normalized[(lastSlash + 1)..]
            : normalized;

        switch (token.ToLowerInvariant())
        {
            case "nearest":
            case "nearestneighbor":
            case "nearestneighbour":
                resampling = ResamplingAlgorithm.NearestNeighbor;
                return true;
            case "linear":
            case "bilinear":
                resampling = ResamplingAlgorithm.Bilinear;
                return true;
            case "cubic":
            case "bicubic":
            case "cubicconvolution":
                resampling = ResamplingAlgorithm.Bicubic;
                return true;
            case "lanczos":
                resampling = ResamplingAlgorithm.Lanczos;
                return true;
            default:
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InterpolationMethodNotSupported,
                    $"INTERPOLATION method '{raw}' is not supported. Supported methods are nearest, linear, and cubic.",
                    Wcs20Utilities.Parameters.Interpolation);
                return false;
        }
    }

    // Returns the SUBSET values that target spatial axes, dropping temporal
    // (phenomenonTime/time/date/ansi) slices which are validated separately.
    private static StringValues FilterSpatialSubsets(
        StringValues subsetValues,
        IReadOnlyList<ZarrPointSliceSelection> additionalSelections)
    {
        var spatial = new List<string?>();
        var filteredAny = false;
        foreach (var value in subsetValues)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                spatial.Add(value);
                continue;
            }

            if (IsTemporalSubset(value))
            {
                filteredAny = true;
                continue;
            }

            var open = value.IndexOf('(', StringComparison.Ordinal);
            if (open > 0 && additionalSelections.Any(selection =>
                    string.Equals(
                        selection.Dimension,
                        value[..open].Trim(),
                        StringComparison.OrdinalIgnoreCase)))
            {
                filteredAny = true;
                continue;
            }

            spatial.Add(value);
        }

        return filteredAny ? new StringValues(spatial.ToArray()) : subsetValues;
    }

    private static bool IsTemporalSubset(string subsetValue)
    {
        var trimmed = subsetValue.Trim();
        var open = trimmed.IndexOf('(', StringComparison.Ordinal);
        if (open <= 0)
        {
            return false;
        }

        return Wcs20Utilities.TemporalAxisLabels.Contains(trimmed[..open].Trim());
    }

    // Recognises the spatial subset axis labels handled by TryParseSubsetEnvelope
    // (the X/E/Long/Lon and Y/N/Lat aliases). Used to single out additional,
    // non-spatial dimension axes for separate validation.
    private static bool IsSpatialAxisLabel(string axisLabel)
        => axisLabel.ToLowerInvariant() switch
        {
            "x" or "e" or "long" or "lon" or "y" or "n" or "lat" => true,
            _ => false,
        };

    // Parses WCS additional-axis syntax into canonical coordinate selections. Axis
    // membership and range checks stay here so WCS can preserve its precise exception
    // codes; the canonical reader remains the only component that plans and reads Zarr.
    private static bool TryValidateAdditionalDimensionSubsets(
        StringValues subsetValues,
        RasterInfo raster,
        IReadOnlyList<ZarrAxis> additionalAxes,
        out IReadOnlyList<ZarrPointSliceSelection> selections,
        out WcsParameterError error)
    {
        var parsedSelections = new List<ZarrPointSliceSelection>();
        selections = parsedSelections;
        error = default;

        foreach (var rawValue in subsetValues)
        {
            if (string.IsNullOrWhiteSpace(rawValue) || IsTemporalSubset(rawValue))
            {
                continue;
            }

            if (!TryParseSingleSubset(rawValue, out var normalizedAxis, out var low, out var high, out _))
            {
                // Could not parse axis(low) / axis(low,high). If the raw label is a
                // recognised spatial axis the spatial parser will surface the precise
                // error; otherwise treat the malformed value as invalid subsetting.
                if (LooksLikeSpatialAxis(rawValue))
                {
                    continue;
                }

                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    "SUBSET values must use axis(low) or axis(low,high) syntax.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            if (IsSpatialAxisLabel(normalizedAxis))
            {
                // Spatial axes are handled by TryParseSubsetEnvelope.
                continue;
            }

            // A well-formed slice/trim on a named axis that is neither spatial nor
            // temporal. Resolve it against the coverage's declared additional axes.
            var axis = FindAdditionalAxis(additionalAxes, normalizedAxis);
            if (axis is null)
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                    $"Unsupported SUBSET axis label '{normalizedAxis}'. This coverage offers the spatial axes (x, y and their E/N/Long/Lat aliases)" +
                    (raster.AcquisitionDate is null ? string.Empty : ", the temporal axis (phenomenonTime),") +
                    (additionalAxes.Count == 0
                        ? " and no additional dimension axes."
                        : $" and the additional dimension axes: {string.Join(", ", additionalAxes.Select(a => a.Name))}."),
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            // Resolve the coordinate value(s) to a grid-index slice. This validates the
            // request against the real axis extent — an out-of-range coordinate is a
            // spec-correct InvalidSubsetting.
            double? reqLow = low;
            double? reqHigh = high;
            var resolved = CfCoordinateAxisIndexer.ResolveIndexRange(axis, reqLow, reqHigh);
            if (!resolved.Succeeded)
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                    resolved.Error ?? $"SUBSET on axis '{normalizedAxis}' does not intersect the coverage.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            if (!NumericTolerance.NearlyEqual(high, low))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                    $"SUBSET on additional axis '{normalizedAxis}' must select one coordinate; multi-coordinate trims are not supported.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            if (parsedSelections.Any(selection =>
                    string.Equals(selection.Dimension, normalizedAxis, StringComparison.OrdinalIgnoreCase)))
            {
                error = new WcsParameterError(
                    Wcs20Utilities.ExceptionCodes.InvalidAxisLabel,
                    $"SUBSET axis '{normalizedAxis}' may be supplied only once.",
                    Wcs20Utilities.Parameters.Subset);
                return false;
            }

            parsedSelections.Add(new ZarrPointSliceSelection(null, axis.Name, low));
        }

        return true;
    }

    private static ZarrAxis? FindAdditionalAxis(IReadOnlyList<ZarrAxis> axes, string axisLabel)
        => axes.FirstOrDefault(axis => string.Equals(axis.Name, axisLabel, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<ZarrAxis> SelectAdditionalDimensionAxes(IEnumerable<ZarrRegistration> registrations)
    {
        var withAxes = ZarrServableRegistrationResolver.OrderServable(registrations)
            .FirstOrDefault(static registration => registration.Metadata is { Axes.Length: > 0 });
        return withAxes?.Metadata is { Axes.Length: > 0 } metadata ? metadata.Axes : [];
    }

    // Resolves the additional (non-spatial, non-temporal) dimension axes a coverage
    // offers from a registered multidimensional (Zarr) store for the layer. Returns an
    // empty list for plain 2D rasters or layers without a scanned Zarr registration.
    private async Task<IReadOnlyList<ZarrAxis>> ResolveAdditionalDimensionAxesAsync(int layerId, CancellationToken cancellationToken)
    {
        try
        {
            var registrations = await _coverageBackend.ListZarrRegistrationsAsync(layerId, cancellationToken).ConfigureAwait(false);
            return SelectAdditionalDimensionAxes(registrations);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // A misconfigured or unavailable Zarr catalog must not break plain raster
            // GetCoverage; fall back to "no additional axes".
            Wcs20Log.ValidationFailed(_logger, Wcs20Utilities.Operations.GetCoverage, ex.Message);
        }

        return [];
    }

    // True when the trimmed SUBSET value's axis label (the text before the first
    // parenthesis) is a recognised spatial axis, regardless of whether the value
    // portion parses — lets the spatial parser own the precise spatial error message.
}
