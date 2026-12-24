// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

// WCS 1.0.0 is served beside 2.0.1 because stock QGIS rejects every later version and cannot open a coverage otherwise.
internal sealed partial class Wcs20Handler
{
    private static readonly XNamespace Wcs10 = Wcs20Utilities.Wcs10Namespace;
    private static readonly XNamespace Gml10 = Wcs20Utilities.Gml10Namespace;

    // GeoTIFF is advertised first because QGIS picks the first format whose name contains tif and gives up when none is advertised.
    private static readonly (string Name, RasterFormat Format)[] _wcs10Formats =
    [
        ("GeoTIFF", RasterFormat.TIFF),
        ("PNG", RasterFormat.PNG),
        ("JPEG", RasterFormat.JPEG),
    ];

    private async Task<IResult> HandleWcs10Async(
        HttpContext context,
        Wcs20RouteScope scope,
        string operation,
        CancellationToken cancellationToken)
    {
        if (string.Equals(operation, Wcs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleWcs10GetCapabilitiesAsync(context, scope, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(operation, Wcs20Utilities.Operations.DescribeCoverage, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleWcs10DescribeCoverageAsync(context, scope, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(operation, Wcs20Utilities.Operations.GetCoverage, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleWcs10GetCoverageAsync(context, scope, cancellationToken).ConfigureAwait(false);
        }

        Wcs20Log.ValidationFailed(_logger, operation, "Unsupported WCS operation.");
        return Wcs10ErrorResults.CreateNotImplemented(
            Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
            $"Unsupported WCS operation '{operation}'. Supported operations are GetCapabilities, DescribeCoverage, and GetCoverage.",
            Wcs20Utilities.Parameters.Request);
    }

    private async Task<IResult> HandleWcs10GetCapabilitiesAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        var coverageResult = await ResolveCoverageListAsync(context, scope, cancellationToken).ConfigureAwait(false);
        if (coverageResult.Error is not null)
        {
            return TranslateResolverError(coverageResult.Error);
        }

        var offerings = new List<XElement>();
        foreach (var coverage in coverageResult.Coverages)
        {
            var lonLatEnvelope = await BuildWcs10LonLatEnvelopeAsync(context, coverage, cancellationToken).ConfigureAwait(false);
            offerings.Add(BuildWcs10CoverageOfferingBrief(coverage, lonLatEnvelope));
        }

        var endpoint = GetCurrentEndpointUrl(context);
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(Wcs10 + "WCS_Capabilities",
                new XAttribute(XNamespace.Xmlns + "wcs", Wcs20Utilities.Wcs10Namespace),
                new XAttribute(XNamespace.Xmlns + "gml", Wcs20Utilities.Gml10Namespace),
                new XAttribute(XNamespace.Xmlns + "xlink", Wcs20Utilities.XLinkNamespace),
                new XAttribute("version", Wcs20Utilities.Version10),
                new XAttribute("updateSequence", "0"),
                BuildWcs10Service(),
                BuildWcs10Capability(endpoint),
                new XElement(Wcs10 + "ContentMetadata", offerings)));

        return Xml(document);
    }

    private static XElement BuildWcs10Service()
        // Schema order for the 1.0 Service element is description, name, label.
        => new(Wcs10 + "Service",
            new XElement(Wcs10 + "description", "Honua Web Coverage Service for raster and coverage data."),
            new XElement(Wcs10 + "name", "Honua WCS"),
            new XElement(Wcs10 + "label", "Honua WCS 1.0.0"),
            // Intentional divergence: WCS 1.0 requires both elements and types them gml:CodeListType, a list of
            // names that cannot carry a free-text statement; the catalog's statements are published by WCS 2.0.
            new XElement(Wcs10 + "fees", "NONE"),
            new XElement(Wcs10 + "accessConstraints", "NONE"));

    internal static XElement BuildWcs10Capability(string endpoint)
    {
        // 1.0 wants the request URL ready for parameter appending, so it carries the
        // trailing '?' by convention, or a trailing '&' when a query (the request's
        // token) is already present.
        var href = !endpoint.Contains('?', StringComparison.Ordinal)
            ? endpoint + "?"
            : endpoint.EndsWith('?') || endpoint.EndsWith('&') ? endpoint : endpoint + "&";

        return new XElement(Wcs10 + "Capability",
            new XElement(Wcs10 + "Request",
                BuildWcs10Operation(Wcs20Utilities.Operations.GetCapabilities, href),
                BuildWcs10Operation(Wcs20Utilities.Operations.DescribeCoverage, href),
                BuildWcs10Operation(Wcs20Utilities.Operations.GetCoverage, href)),
            new XElement(Wcs10 + "Exception",
                new XElement(Wcs10 + "Format", Wcs20Utilities.OgcServiceExceptionContentType)));
    }

    private static XElement BuildWcs10Operation(string operation, string href)
        => new(Wcs10 + operation,
            new XElement(Wcs10 + "DCPType",
                new XElement(Wcs10 + "HTTP",
                    new XElement(Wcs10 + "Get",
                        new XElement(Wcs10 + "OnlineResource",
                            new XAttribute(XLink + "href", href))))));

    private static XElement BuildWcs10CoverageOfferingBrief(WcsCoverage coverage, XElement? lonLatEnvelope)
    {
        var coverageId = FormatCoverageId(coverage.PublicationLayerIndex ?? coverage.LayerId);
        var label = string.IsNullOrWhiteSpace(coverage.Descriptive.Title) ? coverageId : coverage.Descriptive.Title;
        var description = string.IsNullOrWhiteSpace(coverage.Descriptive.Description)
            ? label
            : coverage.Descriptive.Description;

        var children = new List<object>
        {
            new XElement(Wcs10 + "description", description),
            new XElement(Wcs10 + "name", coverageId),
            new XElement(Wcs10 + "label", label),
        };

        if (lonLatEnvelope is not null)
        {
            children.Add(lonLatEnvelope);
        }

        return new XElement(Wcs10 + "CoverageOfferingBrief", children);
    }

    // Null when the extent has no known position in WGS84: native coordinates must not be labelled as WGS84.
    private static async Task<XElement?> BuildWcs10LonLatEnvelopeAsync(
        HttpContext context,
        WcsCoverage coverage,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExtent(coverage.Raster, out var extent))
        {
            return null;
        }

        var srid = extent.Srid ?? coverage.Raster.Srid ?? coverage.Resource.ReadSrid();
        if (srid is not > 0)
        {
            return null;
        }

        var envelope = await TransformEnvelopeAsync(
            context,
            new Envelope(extent.XMin, extent.XMax, extent.YMin, extent.YMax),
            (srid.Value, 4326),
            cancellationToken).ConfigureAwait(false);
        if (envelope is null)
        {
            return null;
        }

        return new XElement(Wcs10 + "lonLatEnvelope",
            new XAttribute("srsName", "urn:ogc:def:crs:OGC:1.3:CRS84"),
            new XElement(Gml10 + "pos", FormatPosition(envelope.MinX, envelope.MinY)),
            new XElement(Gml10 + "pos", FormatPosition(envelope.MaxX, envelope.MaxY)));
    }

    private static async Task<Envelope?> TransformEnvelopeAsync(
        HttpContext context,
        Envelope envelope,
        (int From, int To) srids,
        CancellationToken cancellationToken)
    {
        if (srids.From == srids.To)
        {
            return envelope;
        }

        if (context.RequestServices.GetService<ICoordinateTransformService>() is not { } transforms)
        {
            return null;
        }

        var transformed = await transforms.TransformExtentAsync(
            envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY,
            srids.From, srids.To, cancellationToken).ConfigureAwait(false);
        return transformed is { } box ? new Envelope(box.MinX, box.MaxX, box.MinY, box.MaxY) : null;
    }

    private async Task<IResult> HandleWcs10DescribeCoverageAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        // 1.0 spells the identifier COVERAGE and allows a comma-separated list; omitting
        // it means "describe everything this service offers".
        var requested = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters10.Coverage);

        List<WcsCoverage> coverages = [];
        if (string.IsNullOrWhiteSpace(requested))
        {
            var all = await ResolveCoverageListAsync(context, scope, cancellationToken).ConfigureAwait(false);
            if (all.Error is not null)
            {
                return TranslateResolverError(all.Error);
            }

            coverages.AddRange(all.Coverages);
        }
        else
        {
            var requestedTokens = SplitCsv(requested).ToArray();
            if (requestedTokens.Length > MaxDescribeCoverageIds)
            {
                return Wcs10ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                    $"At most {MaxDescribeCoverageIds} coverages may be requested in a single DescribeCoverage request.",
                    Wcs20Utilities.Parameters10.Coverage);
            }

            var seenCoverages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in requestedTokens)
            {
                if (!seenCoverages.Add(token))
                {
                    continue;
                }

                if (!TryParseCoverageId(token, out var identifier))
                {
                    return Wcs10ErrorResults.CreateBadRequest(
                        Wcs20Utilities.ExceptionCodes10.CoverageNotDefined,
                        $"Coverage '{token}' is not a valid coverage name.",
                        Wcs20Utilities.Parameters10.Coverage);
                }

                var resolved = await ResolveCoverageAsync(context, scope, identifier, cancellationToken).ConfigureAwait(false);
                if (resolved.Error is not null)
                {
                    return TranslateResolverError(resolved.Error);
                }

                if (resolved.Coverage is null)
                {
                    Wcs20Log.CoverageNotFound(_logger, identifier.Raw);
                    return Wcs10ErrorResults.CreateNotFound(
                        Wcs20Utilities.ExceptionCodes10.CoverageNotDefined,
                        $"Coverage '{identifier.Raw}' was not found.",
                        Wcs20Utilities.Parameters10.Coverage);
                }

                coverages.Add(resolved.Coverage.Value);
            }
        }

        var offerings = new List<XElement>(coverages.Count);
        foreach (var coverage in coverages)
        {
            var lonLatEnvelope = await BuildWcs10LonLatEnvelopeAsync(context, coverage, cancellationToken).ConfigureAwait(false);
            if (!TryBuildWcs10CoverageOffering(coverage, lonLatEnvelope, out var offering, out var error))
            {
                return Wcs10ErrorResults.CreateInternalServerError(error ?? "Coverage metadata is incomplete.");
            }

            offerings.Add(offering);
        }

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(Wcs10 + "CoverageDescription",
                new XAttribute(XNamespace.Xmlns + "wcs", Wcs20Utilities.Wcs10Namespace),
                new XAttribute(XNamespace.Xmlns + "gml", Wcs20Utilities.Gml10Namespace),
                new XAttribute("version", Wcs20Utilities.Version10),
                new XAttribute("updateSequence", "0"),
                offerings));

        return Xml(document);
    }

    private static bool TryBuildWcs10CoverageOffering(
        WcsCoverage coverage,
        XElement? lonLatEnvelope,
        out XElement offering,
        out string? error)
    {
        offering = null!;
        error = null;

        if (!TryResolveExtent(coverage.Raster, out var extent))
        {
            error = "Coverage extent is unavailable.";
            return false;
        }

        var srid = extent.Srid ?? coverage.Raster.Srid ?? coverage.Resource.ReadSrid();
        if (srid is null or <= 0)
        {
            error = "Coverage spatial reference is unavailable.";
            return false;
        }

        var coverageId = FormatCoverageId(coverage.PublicationLayerIndex ?? coverage.LayerId);
        var label = string.IsNullOrWhiteSpace(coverage.Descriptive.Title) ? coverageId : coverage.Descriptive.Title;
        var description = string.IsNullOrWhiteSpace(coverage.Descriptive.Description)
            ? label
            : coverage.Descriptive.Description;
        var srsName = CreateWcs10CrsName(srid.Value);

        var children = new List<object>
        {
            new XElement(Wcs10 + "description", description),
            new XElement(Wcs10 + "name", coverageId),
            new XElement(Wcs10 + "label", label),
        };

        if (lonLatEnvelope is not null)
        {
            children.Add(lonLatEnvelope);
        }

        children.Add(BuildWcs10DomainSet(coverage, extent, coverageId, srsName));
        children.Add(BuildWcs10RangeSet(coverage, coverageId));
        children.Add(new XElement(Wcs10 + "supportedCRSs",
            new XElement(Wcs10 + "requestResponseCRSs", srsName)));
        children.Add(new XElement(Wcs10 + "supportedFormats",
            new XAttribute("nativeFormat", _wcs10Formats[0].Name),
            _wcs10Formats.Select(format => new XElement(Wcs10 + "formats", format.Name))));
        children.Add(new XElement(Wcs10 + "supportedInterpolations",
            new XAttribute("default", "nearest neighbor"),
            new XElement(Wcs10 + "interpolationMethod", "nearest neighbor")));

        offering = new XElement(Wcs10 + "CoverageOffering", children);
        return true;
    }

    private static XElement BuildWcs10DomainSet(
        WcsCoverage coverage,
        RasterExtent extent,
        string coverageId,
        string srsName)
    {
        // The provider reads width and height from GridEnvelope high - low, so the grid
        // has to describe the real raster size rather than a placeholder.
        var high = FormattableString.Invariant(
            $"{Math.Max(coverage.Raster.Width - 1, 0)} {Math.Max(coverage.Raster.Height - 1, 0)}");

        var rectifiedGrid = new List<object>
        {
            new XAttribute("dimension", "2"),
            new XAttribute("srsName", srsName),
            new XElement(Gml10 + "limits",
                new XElement(Gml10 + "GridEnvelope",
                    new XElement(Gml10 + "low", "0 0"),
                    new XElement(Gml10 + "high", high))),
            new XElement(Gml10 + "axisName", "x"),
            new XElement(Gml10 + "axisName", "y"),
        };

        if (TryResolveGridVectors(coverage.Raster, extent, out var origin, out var xVector, out var yVector))
        {
            rectifiedGrid.Add(new XElement(Gml10 + "origin",
                new XElement(Gml10 + "pos", FormatPosition(origin.X, origin.Y))));
            rectifiedGrid.Add(new XElement(Gml10 + "offsetVector", FormatPosition(xVector.X, xVector.Y)));
            rectifiedGrid.Add(new XElement(Gml10 + "offsetVector", FormatPosition(yVector.X, yVector.Y)));
        }

        return new XElement(Wcs10 + "domainSet",
            new XElement(Wcs10 + "spatialDomain",
                new XElement(Gml10 + "Envelope",
                    new XAttribute("srsName", srsName),
                    new XElement(Gml10 + "pos", FormatPosition(extent.XMin, extent.YMin)),
                    new XElement(Gml10 + "pos", FormatPosition(extent.XMax, extent.YMax))),
                new XElement(Gml10 + "RectifiedGrid", rectifiedGrid)));
    }

    private static XElement BuildWcs10RangeSet(WcsCoverage coverage, string coverageId)
    {
        var bandCount = Math.Max(coverage.Raster.BandCount, 1);
        var axisDescription = new List<object>
        {
            new XElement(Wcs10 + "name", "bands"),
            new XElement(Wcs10 + "label", "Bands"),
            new XElement(Wcs10 + "values",
                Enumerable.Range(1, bandCount).Select(band =>
                    new XElement(Wcs10 + "singleValue", band.ToString(CultureInfo.InvariantCulture)))),
        };

        var rangeSetChildren = new List<object>
        {
            new XElement(Wcs10 + "name", coverageId),
            new XElement(Wcs10 + "label", "Coverage values"),
            new XElement(Wcs10 + "axisDescription",
                new XElement(Wcs10 + "AxisDescription", axisDescription)),
        };

        if (coverage.Raster.NoDataValue.HasValue)
        {
            rangeSetChildren.Add(new XElement(Wcs10 + "nullValues",
                new XElement(Wcs10 + "singleValue",
                    coverage.Raster.NoDataValue.Value.ToString("R", CultureInfo.InvariantCulture))));
        }

        return new XElement(Wcs10 + "rangeSet",
            new XElement(Wcs10 + "RangeSet", rangeSetChildren));
    }

    // WCS 1.0.0 CRS values use the EPSG:4326 short form, because QGIS cannot resolve the OGC URI form and then builds no layer.
    private static string CreateWcs10CrsName(int srid)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"EPSG:{srid}");

    private async Task<IResult> HandleWcs10GetCoverageAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;

        var requested = GetQueryValue(query, Wcs20Utilities.Parameters10.Coverage);
        if (string.IsNullOrWhiteSpace(requested))
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.MissingParameterValue,
                "GetCoverage requires a COVERAGE parameter.",
                Wcs20Utilities.Parameters10.Coverage);
        }

        if (!TryParseCoverageId(requested.Trim(), out var identifier))
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.CoverageNotDefined,
                $"Coverage '{requested}' is not a valid coverage name.",
                Wcs20Utilities.Parameters10.Coverage);
        }

        var resolved = await ResolveCoverageAsync(context, scope with { RasterMetadata = WcsRasterMetadata.Grid }, identifier, cancellationToken).ConfigureAwait(false);
        if (resolved.Error is not null)
        {
            return TranslateResolverError(resolved.Error);
        }

        if (resolved.Coverage is null)
        {
            Wcs20Log.CoverageNotFound(_logger, identifier.Raw);
            return Wcs10ErrorResults.CreateNotFound(
                Wcs20Utilities.ExceptionCodes10.CoverageNotDefined,
                $"Coverage '{identifier.Raw}' was not found.",
                Wcs20Utilities.Parameters10.Coverage);
        }

        var coverage = resolved.Coverage.Value;

        if (!TryResolveWcs10Format(query, out var outputFormat, out var formatError))
        {
            return formatError!;
        }

        if (!TryResolveExtent(coverage.Raster, out var nativeExtent))
        {
            return Wcs10ErrorResults.CreateInternalServerError("Coverage extent is unavailable.");
        }

        var nativeSrid = nativeExtent.Srid ?? coverage.Raster.Srid ?? coverage.Resource.ReadSrid();
        if (nativeSrid is null or <= 0)
        {
            return Wcs10ErrorResults.CreateInternalServerError("Coverage spatial reference is unavailable.");
        }

        if (!TryResolveWcs10Crs(query, Wcs20Utilities.Parameters10.Crs, nativeSrid.Value, out var requestSrid, out var crsError))
        {
            return crsError!;
        }

        if (!TryResolveWcs10Crs(query, Wcs20Utilities.Parameters10.ResponseCrs, requestSrid, out var responseSrid, out var responseCrsError))
        {
            return responseCrsError!;
        }

        var supportedCrs = await ResolveSupportedCrsAsync([nativeSrid], cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.Crs)) &&
            !supportedCrs.Srids.Contains(requestSrid))
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"CRS 'EPSG:{requestSrid}' is not supported for this coverage.",
                Wcs20Utilities.Parameters10.Crs);
        }

        if (!string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.ResponseCrs)) &&
            !supportedCrs.Srids.Contains(responseSrid))
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"RESPONSE_CRS 'EPSG:{responseSrid}' is not supported for this coverage.",
                Wcs20Utilities.Parameters10.ResponseCrs);
        }

        // An omitted BBOX uses the raster's native extent. Relabeling those coordinates
        // with a different request CRS would clip the wrong area.
        if (string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters.BBox)) &&
            requestSrid != nativeSrid.Value)
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                "BBOX is required when CRS differs from the coverage's native CRS.",
                Wcs20Utilities.Parameters.BBox);
        }

        if (!TryResolveWcs10Envelope(query, nativeExtent, out var envelope, out var envelopeError))
        {
            return envelopeError!;
        }

        // RESX and RESY are measured in the response CRS.
        var hasResolution = !string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.ResX))
            || !string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.ResY));
        var outputEnvelope = hasResolution
            ? await TransformEnvelopeAsync(context, envelope, (requestSrid, responseSrid), cancellationToken).ConfigureAwait(false)
            : envelope;
        if (outputEnvelope is null)
        {
            return Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                "BBOX cannot be expressed in RESPONSE_CRS, so RESX and RESY have no meaning. Use WIDTH and HEIGHT.",
                Wcs20Utilities.Parameters.BBox);
        }

        if (!TryResolveWcs10Size(query, outputEnvelope, coverage.Raster, out var width, out var height, out var sizeError))
        {
            return sizeError!;
        }

        if (!TryResolveWcs10Bands(query, coverage.Raster, out var bands, out var bandsError))
        {
            return bandsError!;
        }

        var rasterQuery = new RasterQuery
        {
            ClipRegion = CreateClipRegion(envelope, requestSrid),
            // BBOX and WIDTH/HEIGHT define the output grid, including NoData
            // padding outside the coverage and samples inside a source cell.
            CoverClipExtent = true,
            OutputSrid = responseSrid,
            OutputFormat = outputFormat,
            OutputWidth = width,
            OutputHeight = height,
            ResamplingAlgorithm = ResamplingAlgorithm.NearestNeighbor,
            Bands = bands,
        };

        var renderWidth = Math.Max(1, width);
        var renderHeight = Math.Max(1, height);
        var renderBands = Math.Max(1, bands?.Length ?? coverage.Raster.BandCount);
        var bytesPerSample = RasterWorkEstimators.ResolveBytesPerSample(coverage.Raster.PixelType);
        var (renderLease, capacityRefusal) = await TryAcquireCoverageRenderLeaseAsync(
            context, (renderWidth, renderHeight, renderBands, bytesPerSample), cancellationToken).ConfigureAwait(false);
        if (capacityRefusal is not null)
        {
            return capacityRefusal is ContentHttpResult
                ? TranslateResolverError(capacityRefusal)
                : capacityRefusal;
        }

        await using (renderLease)
        {
            var result = await _coverageBackend.ExportImageAsync(
                coverage.LayerId,
                coverage.Raster.Id,
                rasterQuery,
                cancellationToken).ConfigureAwait(false);

            Wcs20Log.CoverageReturned(_logger, identifier.Raw, result.Data.Length, result.ContentType);

            return EncodedRasterResults.File(result.Data, result.ContentType);
        }
    }

    private static bool TryResolveWcs10Bands(
        IQueryCollection query,
        RasterInfo raster,
        out int[]? bands,
        out IResult? error)
    {
        bands = null;
        error = null;
        var values = GetQueryValues(query, Wcs20Utilities.Parameters10.Bands);
        if (values.Count == 0)
        {
            return true;
        }

        var bandCount = Math.Max(raster.BandCount, 1);
        var selected = new List<int>();
        var seenBands = new HashSet<int>();
        if (values.Count == 1)
        {
            foreach (var token in (values[0] ?? string.Empty).Split(',', StringSplitOptions.TrimEntries))
            {
                // Reuse the coverage band's validation; 1.0 sends enumerated axis
                // indexes while 2.0 sends named range fields (band1..bandN).
                if (!TryParseBandField("band" + token, bandCount, out var band)
                    || !seenBands.Add(band)
                    || selected.Count >= bandCount)
                {
                    selected.Clear();
                    break;
                }

                selected.Add(band);
            }
        }

        if (selected.Count == 0)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"BANDS must list advertised band indexes from 1 through {bandCount}.",
                Wcs20Utilities.Parameters10.Bands);
            return false;
        }

        bands = selected.ToArray();
        return true;
    }

    private static IResult TranslateResolverError(IResult error)
    {
        // Shared graph resolution returns the WCS 2.0 OWS envelope. Keep its HTTP status,
        // detail and locator, but encode the error for the 1.0 client that made the request.
        if (error is not ContentHttpResult { ResponseContent: { } body } content)
        {
            return Wcs10ErrorResults.CreateInternalServerError("Coverage resolution failed.");
        }

        XElement? exception;
        try
        {
            exception = XDocument.Parse(body)
                .Descendants(XName.Get("Exception", Wcs20Utilities.OwsNamespace))
                .FirstOrDefault();
        }
        catch (XmlException)
        {
            return Wcs10ErrorResults.CreateInternalServerError("Coverage resolution failed.");
        }

        if (exception is null)
        {
            return Wcs10ErrorResults.CreateInternalServerError("Coverage resolution failed.");
        }

        var code = exception.Attribute("exceptionCode")?.Value switch
        {
            Wcs20Utilities.ExceptionCodes.NoSuchCoverage => Wcs20Utilities.ExceptionCodes10.CoverageNotDefined,
            Wcs20Utilities.ExceptionCodes.MissingParameterValue => Wcs20Utilities.ExceptionCodes10.MissingParameterValue,
            _ => Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
        };
        var detail = exception.Element(XName.Get("ExceptionText", Wcs20Utilities.OwsNamespace))?.Value
            ?? "Coverage resolution failed.";
        return Wcs10ErrorResults.Create(content.StatusCode ?? StatusCodes.Status500InternalServerError,
            code, detail, exception.Attribute("locator")?.Value);
    }

    private static bool TryResolveWcs10Format(
        IQueryCollection query,
        out RasterFormat format,
        out IResult? error)
    {
        error = null;
        var requested = GetQueryValue(query, Wcs20Utilities.Parameters.Format);
        if (string.IsNullOrWhiteSpace(requested))
        {
            // 1.0 makes FORMAT mandatory, but defaulting to the native format is more
            // useful than refusing a request that is otherwise complete.
            format = _wcs10Formats[0].Format;
            return true;
        }

        var value = requested.Trim();
        foreach (var (name, candidate) in _wcs10Formats)
        {
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
            {
                format = candidate;
                return true;
            }
        }

        // Accept the content-type spellings too, since 2.0.1 advertises those and a
        // client may carry one over.
        format = value.ToLowerInvariant() switch
        {
            "image/tiff" or "image/geotiff" or "tiff" or "tif" => RasterFormat.TIFF,
            "image/png" or "png" => RasterFormat.PNG,
            "image/jpeg" or "jpeg" or "jpg" => RasterFormat.JPEG,
            _ => RasterFormat.Raw,
        };

        if (format != RasterFormat.Raw)
        {
            return true;
        }

        format = _wcs10Formats[0].Format;
        error = Wcs10ErrorResults.CreateBadRequest(
            Wcs20Utilities.ExceptionCodes10.InvalidFormat,
            $"Format '{value}' is not supported. Supported formats are {string.Join(", ", _wcs10Formats.Select(f => f.Name))}.",
            Wcs20Utilities.Parameters.Format);
        return false;
    }

    private static bool TryResolveWcs10Crs(
        IQueryCollection query,
        string parameterName,
        int fallbackSrid,
        out int srid,
        out IResult? error)
    {
        error = null;
        srid = fallbackSrid;

        var requested = GetQueryValue(query, parameterName);
        if (string.IsNullOrWhiteSpace(requested))
        {
            return true;
        }

        var value = requested.Trim();

        // 1.0 clients send short forms: EPSG:4326, and OGC:CRS84 for lon/lat WGS84.
        if (value.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(value.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
        {
            srid = parsed;
            return true;
        }

        if (value.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith("WGS84", StringComparison.OrdinalIgnoreCase))
        {
            srid = 4326;
            return true;
        }

        error = Wcs10ErrorResults.CreateBadRequest(
            Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
            $"CRS '{value}' could not be interpreted. Use an EPSG:<code> value.",
            parameterName);
        return false;
    }

    private static bool TryResolveWcs10Envelope(
        IQueryCollection query,
        RasterExtent nativeExtent,
        out Envelope envelope,
        out IResult? error)
    {
        error = null;
        envelope = new Envelope(nativeExtent.XMin, nativeExtent.XMax, nativeExtent.YMin, nativeExtent.YMax);

        var bbox = GetQueryValue(query, Wcs20Utilities.Parameters.BBox);
        if (string.IsNullOrWhiteSpace(bbox))
        {
            return true;
        }

        var parts = SplitCsv(bbox);
        if (parts.Length is not (4 or 6))
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                "BBOX must be minx,miny,maxx,maxy.",
                Wcs20Utilities.Parameters.BBox);
            return false;
        }

        var values = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                !double.IsFinite(values[i]))
            {
                error = Wcs10ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                    $"BBOX value '{parts[i]}' must be a finite number.",
                    Wcs20Utilities.Parameters.BBox);
                return false;
            }
        }

        var maxX = parts.Length == 6 ? values[3] : values[2];
        var maxY = parts.Length == 6 ? values[4] : values[3];
        if (values[0] >= maxX || values[1] >= maxY)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                "BBOX minimum values must be less than the maximum values.",
                Wcs20Utilities.Parameters.BBox);
            return false;
        }

        envelope = new Envelope(values[0], maxX, values[1], maxY);
        return true;
    }

    private static bool TryResolveWcs10Size(
        IQueryCollection query,
        Envelope envelope,
        RasterInfo raster,
        out int width,
        out int height,
        out IResult? error)
    {
        error = null;
        width = 0;
        height = 0;

        if (!TryParseWcs10PositiveInt(query, Wcs20Utilities.Parameters10.Width, out width, out error) ||
            !TryParseWcs10PositiveInt(query, Wcs20Utilities.Parameters10.Height, out height, out error))
        {
            return false;
        }

        // Resolve each axis independently. A caller supplying only WIDTH or HEIGHT must
        // not lose that value when the other axis falls back to the raster size.
        if (width == 0 && !TryResolveWcs10ResolutionDimension(
                query, Wcs20Utilities.Parameters10.ResX, envelope.Width, out width, out error))
        {
            return false;
        }
        if (height == 0 && !TryResolveWcs10ResolutionDimension(
                query, Wcs20Utilities.Parameters10.ResY, envelope.Height, out height, out error))
        {
            return false;
        }

        width = width == 0 ? Math.Max(raster.Width, 1) : width;
        height = height == 0 ? Math.Max(raster.Height, 1) : height;

        if (width > MaxWcsOutputDimension || height > MaxWcsOutputDimension)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"Requested output exceeds the {MaxWcsOutputDimension}px limit per dimension.",
                width > MaxWcsOutputDimension ? Wcs20Utilities.Parameters10.Width : Wcs20Utilities.Parameters10.Height);
            return false;
        }

        return true;
    }

    private static bool TryResolveWcs10ResolutionDimension(
        IQueryCollection query,
        string parameterName,
        double span,
        out int dimension,
        out IResult? error)
    {
        dimension = 0;
        error = null;
        var raw = GetQueryValue(query, parameterName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var step) ||
            !double.IsFinite(step) || step <= 0)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"{parameterName} must be a positive finite resolution.",
                parameterName);
            return false;
        }

        var requested = Math.Max(1, Math.Round(span / step));
        if (!double.IsFinite(requested) || requested > MaxWcsOutputDimension)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"Requested output exceeds the {MaxWcsOutputDimension}px limit per dimension.",
                parameterName);
            return false;
        }

        dimension = (int)requested;
        return true;
    }

    private static bool TryParseWcs10PositiveInt(
        IQueryCollection query,
        string parameterName,
        out int value,
        out IResult? error)
    {
        error = null;
        value = 0;

        var raw = GetQueryValue(query, parameterName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            error = Wcs10ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                $"{parameterName} must be a positive integer.",
                parameterName);
            return false;
        }

        value = parsed;
        return true;
    }
}
