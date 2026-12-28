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
    private static readonly XNamespace Wcs = Wcs20Utilities.WcsNamespace;
    private static readonly XNamespace Ows = Wcs20Utilities.OwsNamespace;
    private static readonly XNamespace Crs = Wcs20Utilities.CrsNamespace;
    private static readonly XNamespace Gml = Wcs20Utilities.GmlNamespace;
    private static readonly XNamespace Gmlcov = Wcs20Utilities.GmlcovNamespace;
    private static readonly XNamespace Swe = Wcs20Utilities.SweNamespace;
    private static readonly XNamespace XLink = Wcs20Utilities.XLinkNamespace;
    private static readonly XNamespace Xsi = Wcs20Utilities.XsiNamespace;
    private const string WcsProtocolName = "Wcs";
    // Mirror WMS/OGC Maps per-axis cap to prevent OOM DoS via SCALESIZE=x(N),y(N).
    private const int MaxWcsOutputDimension = 4096;
    private const int MaxDescribeCoverageIds = 50;

    private static readonly HashSet<string> _getCoverageAllowedParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        Wcs20Utilities.Parameters.Service,
        Wcs20Utilities.Parameters.Request,
        Wcs20Utilities.Parameters.Version,
        Wcs20Utilities.Parameters.CoverageId,
        Wcs20Utilities.Parameters.Format,
        Wcs20Utilities.Parameters.Subset,
        Wcs20Utilities.Parameters.SubsettingCrs,
        Wcs20Utilities.Parameters.OutputCrs,
        Wcs20Utilities.Parameters.BBox,
        Wcs20Utilities.Parameters.BBoxCrs,
        Wcs20Utilities.Parameters.RangeSubset,
        Wcs20Utilities.Parameters.ScaleSize,
        Wcs20Utilities.Parameters.ScaleFactor,
        Wcs20Utilities.Parameters.ScaleAxes,
        Wcs20Utilities.Parameters.ScaleExtent,
        Wcs20Utilities.Parameters.Interpolation,
        Wcs20Utilities.Parameters.DateTime,
        Wcs20Utilities.Parameters.Time,
        "token",
    };

    private static readonly HashSet<string> _explicitlyUnsupportedGetCoverageParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "SIZE",
        "WIDTH",
        "HEIGHT",
        "RESOLUTION",
        "MEDIATYPE",
    };

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly Wcs20CoverageBackend _coverageBackend;
    private readonly ICrsRegistry _crsRegistry;
    private readonly ILogger<Wcs20Handler> _logger;

    public Wcs20Handler(
        IMetadataV2GraphProvider graphProvider,
        Wcs20CoverageBackend coverageBackend,
        ICrsRegistry crsRegistry,
        ILogger<Wcs20Handler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _coverageBackend = coverageBackend ?? throw new ArgumentNullException(nameof(coverageBackend));
        _crsRegistry = crsRegistry ?? throw new ArgumentNullException(nameof(crsRegistry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal async Task<IResult> HandleAsync(HttpContext context, Wcs20RouteScope scope)
    {
        ArgumentNullException.ThrowIfNull(context);

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var operation = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Request);
        if (string.IsNullOrWhiteSpace(operation))
        {
            operation = Wcs20Utilities.Operations.GetCapabilities;
        }

        // Closed WCS operation set. A caller-supplied REQUEST must not mint a
        // serving-latency or activity label (SRV-INF-018).
        var telemetryOperation = ResolveTelemetryOperation(operation);
        context.Items[RequestTelemetryClassifier.OperationItemKey] = telemetryOperation;

        var isLegacy = Wcs20Utilities.IsVersion10(
            GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Version),
            GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.AcceptVersions));
        var protocol = isLegacy ? HonuaTelemetry.Protocols.Wcs10 : HonuaTelemetry.Protocols.Wcs20;

        using var telemetry = HonuaTelemetryScope.StartFeature(
            telemetryOperation,
            protocol,
            scope.LayerId?.ToString(CultureInfo.InvariantCulture) ?? scope.ServiceId ?? "service");
        telemetry
            .WithTag(HonuaTelemetry.Tags.Operation, telemetryOperation)
            .WithTag(HonuaTelemetry.Tags.Protocol, protocol);
        if (scope.ServiceId is not null)
        {
            telemetry.WithTag(HonuaTelemetry.Tags.ServiceId, scope.ServiceId);
        }

        Wcs20Log.RequestReceived(_logger, operation, scope.DisplayName);

        try
        {
            var commonError = ValidateCommonParameters(context);
            if (commonError is not null)
            {
                return commonError;
            }

            // Version selection, mirroring how Wfs20DispatcherEndpoint serves WFS 1.0.0
            // and 1.1.0 beside 2.0.0: the routes, endpoint registry entries and
            // telemetry classifiers stay as they are, and only the encoding differs.
            // Stock QGIS speaks WCS 1.0/1.1 only, so without this
            // branch no QGIS client can open a coverage.
            if (isLegacy)
            {
                var legacyResult = await HandleWcs10Async(context, scope, operation, cancellationToken)
                    .ConfigureAwait(false);
                Wcs20Log.RequestCompleted(_logger, operation, scope.DisplayName);
                return legacyResult;
            }

            IResult result;
            if (string.Equals(operation, Wcs20Utilities.Operations.GetCapabilities, StringComparison.OrdinalIgnoreCase))
            {
                result = await HandleGetCapabilitiesAsync(context, scope, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(operation, Wcs20Utilities.Operations.DescribeCoverage, StringComparison.OrdinalIgnoreCase))
            {
                result = await HandleDescribeCoverageAsync(context, scope, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(operation, Wcs20Utilities.Operations.GetCoverage, StringComparison.OrdinalIgnoreCase))
            {
                result = await HandleGetCoverageAsync(context, scope, telemetry, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Wcs20Log.ValidationFailed(_logger, operation, "Unsupported WCS operation.");
                result = Wcs20ErrorResults.CreateNotImplemented(
                    Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                    $"Unsupported WCS operation '{operation}'. Supported operations are GetCapabilities, DescribeCoverage, and GetCoverage.",
                    Wcs20Utilities.Parameters.Request);
            }

            Wcs20Log.RequestCompleted(_logger, operation, scope.DisplayName);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RasterAdmissionRejectedException ex)
        {
            return isLegacy
                ? CreateLegacyWcsAdmissionError(context, ex.Decision)
                : CreateWcsAdmissionError(context, ex.Decision);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: this is the outermost WCS request-handling
            // boundary. Every failure is logged, recorded on telemetry, and mapped to
            // a WCS ExceptionReport rather than swallowed or leaked to the client.
            Wcs20Log.RequestFailed(_logger, ex, operation, scope.DisplayName);
            telemetry.RecordException(ex);
            return isLegacy
                ? Wcs10ErrorResults.CreateInternalServerError("Failed to process WCS request.")
                : Wcs20ErrorResults.CreateInternalServerError("Failed to process WCS request.");
        }
    }

    private async Task<IResult> HandleGetCapabilitiesAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        var acceptVersions = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.AcceptVersions);
        if (!string.IsNullOrWhiteSpace(acceptVersions))
        {
            var versions = SplitCsv(acceptVersions);
            var anySupported = versions.Any(candidate =>
                OgcParameterValidator.TryParseVersion(candidate, Wcs20Utilities.SupportedVersions, out _, out _));

            if (versions.Length > 0 && !anySupported)
            {
                return Wcs20ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes.VersionNegotiationFailed,
                    $"Unsupported version. This service supports WCS {Wcs20Utilities.Version} and {Wcs20Utilities.Version10}.",
                    Wcs20Utilities.Parameters.AcceptVersions);
            }
        }

        var acceptFormats = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.AcceptFormats);
        if (!string.IsNullOrWhiteSpace(acceptFormats))
        {
            var formats = SplitCsv(acceptFormats);
            if (formats.Length > 0 &&
                !formats.Any(format => Wcs20Utilities.XmlFormats.Contains(format) || string.Equals(format, "*/*", StringComparison.Ordinal)))
            {
                return Wcs20ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                    "GetCapabilities supports only XML response formats.",
                    Wcs20Utilities.Parameters.AcceptFormats);
            }
        }

        if (!TryParseSections(
                GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Sections),
                out var sections,
                out var sectionsError))
        {
            return Wcs20ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                sectionsError ?? "Invalid sections parameter.",
                Wcs20Utilities.Parameters.Sections);
        }

        var coverageResult = await ResolveCoverageListAsync(context, scope, cancellationToken).ConfigureAwait(false);
        if (coverageResult.Error is not null)
        {
            return coverageResult.Error;
        }

        // Advertise the transformable output/subsetting CRS values (native coverage
        // CRSs plus the default identifiers, filtered to what the registry can resolve)
        // in the ServiceMetadata Extension slot. Single source of truth with GetCoverage
        // validation so what is advertised is exactly what is accepted.
        var supportedCrs = await ResolveSupportedCrsAsync(
                coverageResult.Coverages.Select(GetNativeSrid),
                cancellationToken)
            .ConfigureAwait(false);

        var document = BuildCapabilitiesDocument(context, coverageResult, supportedCrs.Uris, sections);
        return Xml(document);
    }

    private async Task<IResult> HandleDescribeCoverageAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        if (!TryParseCoverageIds(context.Request.Query, out var coverageIds, out var coverageIdError))
        {
            return Wcs20ErrorResults.CreateBadRequest(
                coverageIdError.ExceptionCode,
                coverageIdError.Detail,
                Wcs20Utilities.Parameters.CoverageId);
        }

        var descriptions = new List<XElement>(coverageIds.Length);
        var seenStorageLayerIds = new HashSet<int>();
        foreach (var coverageId in coverageIds)
        {
            var coverage = await ResolveCoverageAsync(context, scope, coverageId, cancellationToken).ConfigureAwait(false);
            if (coverage.Error is not null)
            {
                return coverage.Error;
            }

            if (coverage.Coverage is null)
            {
                Wcs20Log.CoverageNotFound(_logger, coverageId.Raw);
                return Wcs20ErrorResults.CreateNotFound(
                    Wcs20Utilities.ExceptionCodes.NoSuchCoverage,
                    $"Coverage '{coverageId.Raw}' was not found.",
                    Wcs20Utilities.Parameters.CoverageId);
            }

            if (!seenStorageLayerIds.Add(coverage.Coverage.Value.LayerId))
            {
                continue;
            }

            if (!TryBuildCoverageDescription(coverage.Coverage.Value, out var description, out var metadataError))
            {
                return Wcs20ErrorResults.CreateInternalServerError(metadataError ?? "Coverage metadata is incomplete.");
            }

            descriptions.Add(description);
        }

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(Wcs + "CoverageDescriptions",
                RootNamespaceAttributes(),
                new XAttribute(Xsi + "schemaLocation",
                    $"{Wcs20Utilities.WcsNamespace} http://schemas.opengis.net/wcs/2.0/wcsAll.xsd"),
                descriptions));

        return Xml(document);
    }

    private async Task<IResult> HandleGetCoverageAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        HonuaTelemetryScope telemetry,
        CancellationToken cancellationToken)
    {
        var unsupportedParameterError = ValidateGetCoverageParameters(context.Request.Query);
        if (unsupportedParameterError is not null)
        {
            return unsupportedParameterError;
        }

        if (!TryParseCoverageIds(context.Request.Query, out var coverageIds, out var coverageIdError))
        {
            return Wcs20ErrorResults.CreateBadRequest(
                coverageIdError.ExceptionCode,
                coverageIdError.Detail,
                Wcs20Utilities.Parameters.CoverageId);
        }

        if (coverageIds.Length != 1)
        {
            return Wcs20ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                "GetCoverage accepts exactly one COVERAGEID value.",
                Wcs20Utilities.Parameters.CoverageId);
        }

        var coverageId = coverageIds[0];
        var coverage = await ResolveCoverageAsync(context, scope with { RasterMetadata = WcsRasterMetadata.Grid }, coverageId, cancellationToken).ConfigureAwait(false);
        if (coverage.Error is not null)
        {
            return coverage.Error;
        }

        if (coverage.Coverage is null)
        {
            Wcs20Log.CoverageNotFound(_logger, coverageId.Raw);
            return Wcs20ErrorResults.CreateNotFound(
                Wcs20Utilities.ExceptionCodes.NoSuchCoverage,
                $"Coverage '{coverageId.Raw}' was not found.",
                Wcs20Utilities.Parameters.CoverageId);
        }

        if (!TryParseCoverageFormat(
                GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Format),
                out var outputFormat,
                out var formatContentType))
        {
            return Wcs20ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                "FORMAT must be one of image/tiff, image/png, or image/jpeg.",
                Wcs20Utilities.Parameters.Format);
        }

        // Additional (non-spatial, non-temporal) dimension axes this coverage declares
        // via a registered multidimensional (Zarr) store for the layer. Empty
        // for plain 2D rasters.
        var additionalAxes = await ResolveAdditionalDimensionAxesAsync(
            coverage.Coverage.Value.LayerId, cancellationToken).ConfigureAwait(false);

        // Bounded set of transformable output/subsetting CRS values for this coverage,
        // resolved from the same source of truth advertised in GetCapabilities. A
        // parseable OUTPUTCRS/SUBSETTINGCRS/BBOXCRS outside this set is rejected with a
        // protocol-correct 400 rather than reaching ST_Transform with an unknown SRID.
        var supportedCrs = await ResolveSupportedCrsAsync(
                [GetNativeSrid(coverage.Coverage.Value)],
                cancellationToken)
            .ConfigureAwait(false);

        if (!TryResolveCoverageQuery(
                context.Request.Query,
                coverage.Coverage.Value.Raster,
                additionalAxes,
                outputFormat,
                supportedCrs.Srids,
                out var query,
                out var sliceBounds,
                out var trim,
                out var sliceSelections,
                out var queryError))
        {
            Wcs20Log.ValidationFailed(_logger, Wcs20Utilities.Operations.GetCoverage, queryError.Detail);
            return CreateGetCoverageParameterError(queryError);
        }

        var (grid, gridError) = await ResolveCoverageGridAsync(
            context, new CoverageGridSource(coverage.Coverage.Value.Raster, trim), cancellationToken).ConfigureAwait(false);
        if (gridError is { } invalidGrid)
        {
            Wcs20Log.ValidationFailed(_logger, Wcs20Utilities.Operations.GetCoverage, invalidGrid.Detail);
            return CreateGetCoverageParameterError(invalidGrid);
        }

        query = grid.ApplyScaling(query);
        if (grid.CoversCoverage)
        {
            query = query with { ClipRegion = null };
        }

        if (!TryApplyTemporalSubset(context.Request.Query, coverage.Coverage.Value.Raster, out var temporalError))
        {
            Wcs20Log.ValidationFailed(_logger, Wcs20Utilities.Operations.GetCoverage, temporalError.Detail);
            return CreateGetCoverageParameterError(temporalError);
        }

        telemetry
            .WithTag(HonuaTelemetry.Tags.LayerId, coverage.Coverage.Value.LayerId)
            .WithTag("honua.coverage.id", coverageId.Raw)
            .WithTag("honua.output.format", formatContentType);

        var renderWidth = Math.Max(1, grid.Width);
        var renderHeight = Math.Max(1, grid.Height);
        var renderBands = Math.Max(1, query.Bands?.Length ?? coverage.Coverage.Value.Raster.BandCount);
        var bytesPerSample = RasterWorkEstimators.ResolveBytesPerSample(coverage.Coverage.Value.Raster.PixelType);
        var (renderLease, capacityRefusal) = await TryAcquireCoverageRenderLeaseAsync(
            context, (renderWidth, renderHeight, renderBands, bytesPerSample), cancellationToken).ConfigureAwait(false);
        if (capacityRefusal is not null)
        {
            return capacityRefusal;
        }

        await using (renderLease)
        {
            if (sliceSelections.Count > 0)
            {
                return await HandleZarrGetCoverageAsync(
                        coverageId,
                        coverage.Coverage.Value,
                        query,
                        sliceBounds,
                        grid.Width,
                        grid.Height,
                        sliceSelections,
                        telemetry,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return await ExportCoverageResultAsync(
                (coverageId, coverage.Coverage.Value),
                (query, telemetry),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IResult> HandleZarrGetCoverageAsync(
        WcsCoverageIdentifier coverageId,
        WcsCoverage coverage,
        RasterQuery query,
        RasterExtent? bounds,
        int outputWidth,
        int outputHeight,
        IReadOnlyList<ZarrPointSliceSelection> selections,
        HonuaTelemetryScope telemetry,
        CancellationToken cancellationToken)
    {
        if (query.OutputFormat != RasterFormat.PNG)
        {
            return Wcs20ErrorResults.CreateNotImplemented(
                Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                "Coordinate-selected Zarr coverage slices currently support FORMAT=image/png only.",
                Wcs20Utilities.Parameters.Format);
        }

        if ((query.OutputSrid is { } outputSrid && outputSrid != coverage.Raster.Srid) ||
            (bounds?.Srid is { } boundsSrid && boundsSrid != coverage.Raster.Srid))
        {
            return Wcs20ErrorResults.CreateNotImplemented(
                Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                "Coordinate-selected Zarr coverage slices require native-CRS subsetting and output.",
                Wcs20Utilities.Parameters.OutputCrs);
        }

        if (query.ResamplingAlgorithm != ResamplingAlgorithm.NearestNeighbor)
        {
            return Wcs20ErrorResults.CreateNotImplemented(
                Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                "Coordinate-selected Zarr coverage slices support nearest-neighbor interpolation only.",
                Wcs20Utilities.Parameters.Interpolation);
        }

        // RANGESUBSET (band selection) is parsed by the shared coverage-query resolver
        // into query.Bands, but the Zarr slice path renders a single-band grayscale PNG
        // from one range field. Rather than silently ignore the selection and return the
        // primary-variable render with 200, reject it explicitly. Full multi-band Zarr
        // composition is an explicit non-goal.
        if (query.Bands is { Length: > 0 })
        {
            return Wcs20ErrorResults.CreateNotImplemented(
                Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                "Coordinate-selected Zarr coverage slices do not support RANGESUBSET band selection; the coverage is served as a single-band grayscale render.",
                Wcs20Utilities.Parameters.RangeSubset);
        }

        if (outputWidth > MaxWcsOutputDimension || outputHeight > MaxWcsOutputDimension ||
            (long)outputWidth * outputHeight > 16L * 1024L * 1024L)
        {
            // The offending parameter is the scaling request only when scaling actually
            // widened the output; otherwise the coverage's native grid exceeds the limit
            // and the client must down-scale it, so point at COVERAGEID rather than a
            // SCALESIZE the request never carried.
            var scalingRequested = query.OutputWidth.HasValue || query.OutputHeight.HasValue;
            return Wcs20ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                scalingRequested
                    ? $"Requested Zarr slice output exceeds the {MaxWcsOutputDimension}-pixel per-axis limit."
                    : $"The coverage native grid exceeds the {MaxWcsOutputDimension}-pixel per-axis limit; supply SCALESIZE or SCALEFACTOR to down-scale it.",
                scalingRequested ? Wcs20Utilities.Parameters.ScaleSize : Wcs20Utilities.Parameters.CoverageId);
        }

        telemetry.WithTag("honua.slice.selection_count", selections.Count);
        var read = await _coverageBackend.ReadZarrSliceAsync(
                coverage.LayerId,
                new ZarrRasterSliceReadRequest(
                    bounds,
                    coverage.Raster.Srid,
                    outputWidth,
                    outputHeight,
                    selections),
                cancellationToken)
            .ConfigureAwait(false);

        if (read.Status != ZarrRasterSliceReadStatus.Success)
        {
            var detail = read.Error ?? "The coordinate-selected coverage slice could not be read.";
            Wcs20Log.ValidationFailed(_logger, Wcs20Utilities.Operations.GetCoverage, detail);
            return read.Status switch
            {
                ZarrRasterSliceReadStatus.RegistrationNotFound or ZarrRasterSliceReadStatus.ReaderUnavailable
                    => Wcs20ErrorResults.CreateNotImplemented(
                        Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                        detail,
                        Wcs20Utilities.Parameters.Subset),
                ZarrRasterSliceReadStatus.InvalidSelection or ZarrRasterSliceReadStatus.OutsideCoverage
                    => Wcs20ErrorResults.CreateNotFound(
                        Wcs20Utilities.ExceptionCodes.InvalidSubsetting,
                        detail,
                        Wcs20Utilities.Parameters.Subset),
                _ => Wcs20ErrorResults.CreateInternalServerError(
                    "The coordinate-selected coverage slice could not be read from its backing store."),
            };
        }

        var raster = read.Raster!.Value;
        telemetry
            .WithTag("honua.slice.variable", read.Variable)
            .WithTag("honua.result.bytes", raster.Data.Length)
            .WithTag("honua.result.content_type", raster.ContentType);
        telemetry.SetSuccess(1);
        Wcs20Log.CoverageReturned(_logger, coverageId.Raw, raster.Data.Length, raster.ContentType);
        return EncodedRasterResults.File(raster.Data, raster.ContentType);
    }
}
