// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Parsing;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Microsoft.Extensions.Logging;
using NetTopologySuite;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal sealed record BoundingBox(double MinX, double MinY, double MaxX, double MaxY);

internal sealed class OgcFilterRequest
{
    public required HttpRequest Request { get; init; }
    public required MetadataV2Object Resource { get; init; }
    public string? Filter { get; init; }
    public string? Bbox { get; init; }
    public string? Datetime { get; init; }
    public string? Crs { get; init; }
    public OgcExposedFieldMapping? ExposedFields { get; init; }
    public IReadOnlySet<string>? SqlQueryParameterNames { get; init; }
}

internal sealed partial class OgcFilterProcessor
{
    private const string InvalidCqlFilterPrefix = "Invalid CQL filter";
    private const string FilterLangCql2Text = "cql2-text";
    private const string FilterLangCql2Json = "cql2-json";
    private const string InvalidFilterProcessingMessage = "Invalid filter parameters.";
    private const string InvalidCqlSyntaxMessage = "Syntax error in filter expression.";

    internal sealed class FilterProcessingResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public string? CombinedFilter { get; init; }
        public SqlFragment? SqlFilter { get; init; }
        public SpatialFilter? SpatialFilter { get; init; }
        public TemporalFilter? TemporalFilter { get; init; }
        public bool IncludeNullGeometry { get; init; }
        public CrsDefinition CrsDefinition { get; init; }

        public static FilterProcessingResult Success(
            string? combinedFilter,
            SqlFragment? sqlFilter,
            SpatialFilter? spatialFilter,
            TemporalFilter? temporalFilter,
            bool includeNullGeometry,
            CrsDefinition crsDefinition)
            => new()
            {
                IsSuccess = true,
                CombinedFilter = combinedFilter,
                SqlFilter = sqlFilter,
                SpatialFilter = spatialFilter,
                TemporalFilter = temporalFilter,
                IncludeNullGeometry = includeNullGeometry,
                CrsDefinition = crsDefinition
            };

        public static FilterProcessingResult Failure(string errorMessage)
            => new()
            {
                IsSuccess = false,
                ErrorMessage = errorMessage
            };
    }

    private readonly IFilterExpressionService _filterExpressionService;
    private readonly ICrsRegistry _crsRegistry;
    private readonly ILogger<OgcFilterProcessor> _logger;

    public OgcFilterProcessor(
        IFilterExpressionService filterExpressionService,
        ICrsRegistry crsRegistry,
        ILogger<OgcFilterProcessor> logger)
    {
        _filterExpressionService = filterExpressionService ?? throw new ArgumentNullException(nameof(filterExpressionService));
        _crsRegistry = crsRegistry ?? throw new ArgumentNullException(nameof(crsRegistry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private readonly record struct CqlFilterInput(
        HttpRequest Request,
        OgcExposedFieldMapping ExposedFields,
        string? Filter)
    {
        public IReadOnlySet<string>? SqlQueryParameterNames { get; init; }
    }

    public async Task<FilterProcessingResult> ProcessFiltersAsync(
        OgcFilterRequest filterRequest,
        CancellationToken cancellationToken)
    {
        var request = filterRequest.Request;
        var resource = filterRequest.Resource;
        var filter = filterRequest.Filter;
        var bbox = filterRequest.Bbox;
        var datetime = filterRequest.Datetime;
        var crs = filterRequest.Crs;
        var exposed = filterRequest.ExposedFields ?? OgcExposedFieldMapping.For(resource);
        try
        {
            var filterLang = OgcCommonUtilities.GetQueryValue(request, "filter-lang");
            var filterCrs = OgcCommonUtilities.GetQueryValue(request, "filter-crs");
            var bboxCrs = OgcCommonUtilities.GetQueryValue(request, "bbox-crs");

            var filterLangResult = TryResolveFilterLanguage(filterLang);
            if (!filterLangResult.IsSuccess)
            {
                return FilterProcessingResult.Failure(filterLangResult.ErrorMessage!);
            }

            var supportedCrs = await OgcFeaturesUtilities.GetSupportedCrsDefinitionsAsync(
                resource,
                _crsRegistry,
                cancellationToken).ConfigureAwait(false);
            var crsResolution = await OgcFeaturesUtilities.TryResolveCrsAsync(
                crs,
                supportedCrs,
                _crsRegistry,
                cancellationToken).ConfigureAwait(false);
            if (!crsResolution.IsSuccess)
            {
                return FilterProcessingResult.Failure(crsResolution.Error!);
            }

            var crsDefinition = crsResolution.Definition;

            if (!string.IsNullOrWhiteSpace(filterCrs) && string.IsNullOrWhiteSpace(filter))
            {
                return FilterProcessingResult.Failure("filter-crs requires a filter parameter.");
            }

            var defaultFilterCrsResolution = await OgcFeaturesUtilities.TryResolveCrsAsync(
                OgcFeaturesUtilities.Crs84Uri,
                supportedCrs,
                _crsRegistry,
                cancellationToken).ConfigureAwait(false);
            if (!defaultFilterCrsResolution.IsSuccess)
            {
                return FilterProcessingResult.Failure(
                    defaultFilterCrsResolution.Error ?? "Unable to resolve default filter CRS.");
            }

            var filterCrsDefinition = defaultFilterCrsResolution.Definition;
            if (!string.IsNullOrWhiteSpace(filterCrs))
            {
                var filterCrsResolution = await OgcFeaturesUtilities.TryResolveCrsAsync(
                    filterCrs,
                    supportedCrs,
                    _crsRegistry,
                    cancellationToken).ConfigureAwait(false);
                if (!filterCrsResolution.IsSuccess)
                {
                    return FilterProcessingResult.Failure(filterCrsResolution.Error!);
                }

                filterCrsDefinition = filterCrsResolution.Definition;
            }

            var bboxCrsDefinition = defaultFilterCrsResolution.Definition;
            if (!string.IsNullOrWhiteSpace(bboxCrs))
            {
                var bboxCrsResolution = await OgcFeaturesUtilities.TryResolveCrsAsync(
                    bboxCrs,
                    supportedCrs,
                    _crsRegistry,
                    cancellationToken).ConfigureAwait(false);
                if (!bboxCrsResolution.IsSuccess)
                {
                    return FilterProcessingResult.Failure(bboxCrsResolution.Error!);
                }

                bboxCrsDefinition = bboxCrsResolution.Definition;
            }

            FilterExpression? filterExpression = null;
            string? combinedFilter = null;

            var cqlResult = ParseAndRewriteCqlFilter(
                new CqlFilterInput(request, exposed, filter)
                {
                    SqlQueryParameterNames = filterRequest.SqlQueryParameterNames,
                },
                filterLangResult.ResolvedLanguage);
            if (!cqlResult.IsSuccess)
            {
                return FilterProcessingResult.Failure(cqlResult.ErrorMessage!);
            }

            filterExpression = cqlResult.FilterExpression;
            combinedFilter = cqlResult.CombinedFilter;

            if (filterExpression != null)
            {
                var supportedSrids = supportedCrs.Values
                    .Select(static definition => definition.Srid)
                    .ToHashSet();

                var unsupportedSrid = FilterGeometryCrsValidator.GetExplicitGeometrySrids(filterExpression)
                    .Cast<int?>()
                    .FirstOrDefault(srid => !supportedSrids.Contains(srid!.Value));
                if (unsupportedSrid.HasValue)
                {
                    return FilterProcessingResult.Failure(
                        $"{InvalidCqlFilterPrefix}: Unsupported explicit geometry CRS 'EPSG:{unsupportedSrid}' for this collection.");
                }
            }

            if (filterExpression != null && !string.IsNullOrWhiteSpace(filterCrs))
            {
                filterExpression = Cql2FilterProcessor.ApplyFilterCrs(filterExpression, filterCrsDefinition);
            }

            if (filterExpression != null)
            {
                filterExpression = Cql2FilterProcessor.NormalizeFilterAxisOrder(filterExpression, filterCrsDefinition.AxisOrder);
                if (!Cql2FilterProcessor.TryValidateFilterGeometries(filterExpression, out var geometryValidationError))
                {
                    return FilterProcessingResult.Failure(
                        $"{InvalidCqlFilterPrefix}: {SanitizeCqlErrorMessage(geometryValidationError ?? "Invalid filter.")}");
                }
            }

            SqlFragment? sqlFilter = null;
            if (filterExpression != null)
            {
                var translationResult = _filterExpressionService.Translate(filterExpression, resource);
                if (!translationResult.IsSuccess)
                {
                    return FilterProcessingResult.Failure(
                        $"{InvalidCqlFilterPrefix}: {SanitizeCqlErrorMessage(translationResult.ErrorMessage ?? "Invalid filter.")}");
                }

                sqlFilter = translationResult.SqlFilter;
            }

            var bboxResult = ProcessBboxFilter(bbox, bboxCrsDefinition, resource);
            if (!bboxResult.IsSuccess)
            {
                return FilterProcessingResult.Failure(bboxResult.ErrorMessage!);
            }

            var temporalResult = ProcessTemporalFilter(datetime, resource);
            if (!temporalResult.IsSuccess)
            {
                return FilterProcessingResult.Failure(temporalResult.ErrorMessage!);
            }

            // OGC API - Features Part 1 (17-069r4) Requirement 24 C: bbox SHALL also match features with no geometry.
            var includeNullGeometry = true;

            return FilterProcessingResult.Success(
                combinedFilter,
                sqlFilter,
                bboxResult.SpatialFilter,
                temporalResult.TemporalFilter,
                includeNullGeometry,
                crsDefinition);
        }
        // Intentionally generic: this is the filter-processing boundary between the protocol
        // layer and the shared filter/CRS pipeline; any unanticipated failure must map to a
        // protocol-compliant validation failure rather than propagate as a 500.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FilterLog.FilterProcessingFailed(_logger, ex);
            return FilterProcessingResult.Failure(InvalidFilterProcessingMessage);
        }
    }

    private CqlFilterResult ParseAndRewriteCqlFilter(
        CqlFilterInput cqlInput,
        string resolvedLanguage)
    {
        var parsed = string.Equals(resolvedLanguage, FilterLangCql2Json, StringComparison.OrdinalIgnoreCase)
            ? ProcessCql2JsonFilter(cqlInput)
            : ProcessCql2TextFilter(cqlInput);
        if (!parsed.IsSuccess || parsed.FilterExpression is null)
        {
            return parsed;
        }

        var exposed = cqlInput.ExposedFields;
        var computedFilterField = exposed.FindComputedFieldInFilter(parsed.FilterExpression);
        if (computedFilterField is not null)
        {
            return CqlFilterResult.Failure(
                $"{InvalidCqlFilterPrefix}: Computed field '{computedFilterField}' is not filterable.");
        }

        return CqlFilterResult.Success(exposed.RewriteFilter(parsed.FilterExpression), parsed.CombinedFilter);
    }

    private CqlFilterResult ProcessCql2JsonFilter(CqlFilterInput input)
    {
        var filter = input.Filter;
        FilterExpression? jsonFilterExpression = null;
        var jsonParseResult = _filterExpressionService.Parse(FilterLanguage.Cql2Json, filter);
        if (!jsonParseResult.IsSuccess)
        {
            return CqlFilterResult.Failure($"{InvalidCqlFilterPrefix}: {SanitizeCqlErrorMessage(jsonParseResult.ErrorMessage ?? "Invalid filter.")}");
        }

        jsonFilterExpression = jsonParseResult.Expression;

        var queryableResult = TryBuildCombinedFilter(input with { Filter = null });
        if (!queryableResult.IsSuccess)
        {
            return CqlFilterResult.Failure(queryableResult.ErrorMessage!);
        }

        FilterExpression? queryableExpression = null;
        var combinedFilter = queryableResult.CombinedFilter;

        var queryableParseResult = _filterExpressionService.Parse(FilterLanguage.Cql2Text, combinedFilter);
        if (!queryableParseResult.IsSuccess)
        {
            return CqlFilterResult.Failure($"{InvalidCqlFilterPrefix}: {SanitizeCqlErrorMessage(queryableParseResult.ErrorMessage ?? "Invalid filter.")}");
        }

        queryableExpression = queryableParseResult.Expression;

        var finalExpression = CombineFilters(jsonFilterExpression, queryableExpression);
        return CqlFilterResult.Success(finalExpression, combinedFilter);
    }

    private CqlFilterResult ProcessCql2TextFilter(CqlFilterInput input)
    {
        var combinedResult = TryBuildCombinedFilter(input);
        if (!combinedResult.IsSuccess)
        {
            return CqlFilterResult.Failure(combinedResult.ErrorMessage!);
        }

        var combinedFilter = combinedResult.CombinedFilter;
        FilterExpression? filterExpression = null;

        var parseResult = _filterExpressionService.Parse(FilterLanguage.Cql2Text, combinedFilter);
        if (!parseResult.IsSuccess)
        {
            return CqlFilterResult.Failure($"{InvalidCqlFilterPrefix}: {SanitizeCqlErrorMessage(parseResult.ErrorMessage ?? "Invalid filter.")}");
        }

        filterExpression = parseResult.Expression;

        return CqlFilterResult.Success(filterExpression, combinedFilter);
    }

    private static FilterLanguageResult TryResolveFilterLanguage(string? filterLang)
    {
        var resolved = FilterLangCql2Text;

        if (string.IsNullOrWhiteSpace(filterLang))
        {
            return FilterLanguageResult.Success(resolved);
        }

        // GDAL 3.8 emits the draft spelling for its CQL attribute expressions.
        // Parse and validate it through the same CQL2 text pipeline.
        if (string.Equals(filterLang, "cql-text", StringComparison.OrdinalIgnoreCase))
        {
            return FilterLanguageResult.Success(FilterLangCql2Text);
        }

        if (string.Equals(filterLang, FilterLangCql2Text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(filterLang, FilterLangCql2Json, StringComparison.OrdinalIgnoreCase))
        {
            resolved = filterLang.Trim();
            return FilterLanguageResult.Success(resolved);
        }

        return FilterLanguageResult.Failure($"Unsupported filter language '{filterLang}'.");
    }

    private static CombinedFilterResult TryBuildCombinedFilter(CqlFilterInput input)
    {
        var filter = input.Filter;
        var request = input.Request;
        var fragments = new List<string>();

        if (!string.IsNullOrWhiteSpace(filter))
        {
            // BH6-007: Wrap the user filter in parentheses before combining with
            // queryable field predicates. Without the parens, a top-level OR inside
            // the user filter binds more tightly to the queryable AND than intended —
            // e.g. `a OR b AND field = 'x'` is parsed as `a OR (b AND field = 'x')`
            // instead of the correct `(a OR b) AND field = 'x'`.
            fragments.Add($"({filter.Trim()})");
        }

        foreach (var (key, values) in request.Query)
        {
            var queryable = TryBuildQueryableFragment(key, values, input.ExposedFields, input.SqlQueryParameterNames);
            if (queryable.Error is not null)
            {
                return CombinedFilterResult.Failure(queryable.Error);
            }

            if (queryable.Fragment is not null)
            {
                fragments.Add(queryable.Fragment);
            }
        }

        var combinedFilter = fragments.Count == 0 ? null : string.Join(" AND ", fragments);
        return CombinedFilterResult.Success(combinedFilter);
    }

    private static (string? Fragment, string? Error) TryBuildQueryableFragment(
        string key,
        Microsoft.Extensions.Primitives.StringValues values,
        OgcExposedFieldMapping exposedFields,
        IReadOnlySet<string>? sqlQueryParameterNames = null)
    {
        if (OgcFeaturesUtilities.AllowedQueryParameters.Items.Contains(key)
            || (sqlQueryParameterNames is not null && sqlQueryParameterNames.Contains(key)))
        {
            return (null, null);
        }

        if (values.Count > 1)
        {
            return (null, $"Parameter '{key}' must not be specified more than once.");
        }

        if (string.IsNullOrWhiteSpace(values))
        {
            return (null, null);
        }

        var field = exposedFields.FindField(key);
        if (field == null)
        {
            return (null, $"Unknown query parameter: {key}");
        }

        if (OgcExposedFieldMapping.IsComputed(field))
        {
            return (null, $"Computed field '{key}' is not filterable.");
        }

        if (!OgcFeaturesUtilities.IsSimpleQueryableField(field))
        {
            return (null, $"Field '{field.Name}' is not queryable.");
        }

        var formatResult = TryFormatQueryableValue(field, values.ToString());
        if (!formatResult.IsSuccess)
        {
            return (null, formatResult.ErrorMessage!);
        }

        // RewriteFilter resolves published names once the complete CQL expression has been parsed.
        var identifier = SqlIdentifier.QuoteIdentifier(exposedFields.ExposedNameOf(field));
        return ($"{identifier} = {formatResult.Literal}", null);
    }

    private static QueryableValueResult TryFormatQueryableValue(MetadataV2Field field, string value)
    {
        switch (field.Type)
        {
            case MetadataV2FieldType.Integer:
            case MetadataV2FieldType.BigInteger:
                if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
                {
                    return QueryableValueResult.Failure($"Invalid value for '{field.Name}'.");
                }
                return QueryableValueResult.Success(FormattableString.Invariant($"{longValue}"));

            case MetadataV2FieldType.Double:
            case MetadataV2FieldType.Float:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue)
                    || !double.IsFinite(doubleValue))
                {
                    return QueryableValueResult.Failure($"Invalid value for '{field.Name}'.");
                }
                return QueryableValueResult.Success(FormattableString.Invariant($"{doubleValue}"));

            case MetadataV2FieldType.Decimal:
                if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue))
                {
                    return QueryableValueResult.Failure($"Invalid value for '{field.Name}'.");
                }
                return QueryableValueResult.Success(FormattableString.Invariant($"{decimalValue}"));

            case MetadataV2FieldType.Boolean:
                if (!bool.TryParse(value, out var boolValue))
                {
                    return QueryableValueResult.Failure($"Invalid value for '{field.Name}'.");
                }
                return QueryableValueResult.Success(boolValue ? "true" : "false");

            default:
                var escaped = value.Replace("'", "''", StringComparison.Ordinal);
                return QueryableValueResult.Success($"'{escaped}'");
        }
    }

    private static TemporalFilterResult ProcessTemporalFilter(string? datetime, MetadataV2Object resource)
    {
        if (!OgcTemporalFilterParser.TryParseRange(datetime, out var start, out var end, out var rangeError))
        {
            return TemporalFilterResult.Failure(rangeError ?? "Invalid datetime parameter.");
        }

        if ((start is not null || end is not null) &&
            string.IsNullOrWhiteSpace(resource.Temporal?.StartTimeField))
        {
            return TemporalFilterResult.Success(null);
        }

        if (OgcTemporalFilterParser.TryParse(datetime, resource, out var temporalFilter, out var errorMessage))
        {
            return TemporalFilterResult.Success(temporalFilter.IncludingUndated());
        }

        return TemporalFilterResult.Failure(errorMessage ?? "Invalid datetime parameter.");
    }

    private BboxFilterResult ProcessBboxFilter(
        string? bboxValue,
        CrsDefinition crsDefinition,
        MetadataV2Object resource)
    {
        var bboxResult = TryParseBbox(bboxValue, crsDefinition);
        if (!bboxResult.IsSuccess)
        {
            return BboxFilterResult.Failure(bboxResult.ErrorMessage!);
        }

        if (bboxResult.BoundingBox == null)
        {
            return BboxFilterResult.Success(null);
        }

        if (resource.Spatial is null || resource.Spatial.GeometryType == MetadataV2GeometryType.None)
        {
            return BboxFilterResult.Success(null);
        }

        var spatialFilter = CreateBboxSpatialFilter(bboxResult.BoundingBox, crsDefinition.Srid);
        return BboxFilterResult.Success(spatialFilter);
    }

    private static FilterExpression? CombineFilters(FilterExpression? left, FilterExpression? right)
    {
        if (left == null)
        {
            return right;
        }

        if (right == null)
        {
            return left;
        }

        return new BinaryExpression(left, BinaryOperator.And, right);
    }

    private BboxParseResult TryParseBbox(string? bboxValue, CrsDefinition crsDefinition)
    {
        if (string.IsNullOrWhiteSpace(bboxValue))
        {
            return BboxParseResult.Success(null);
        }

        Span<double> parts = stackalloc double[6];
        if (!bboxValue.AsSpan().TryParseDoubles(parts, ",".AsSpan(), out var partCount, out var parseError))
        {
            if (partCount == 0 && parseError == "Value list is empty.")
            {
                return BboxParseResult.Failure("Bounding box must contain 4 or 6 comma-separated values.");
            }

            return BboxParseResult.Failure("Bounding box coordinates must be valid numbers.");
        }

        if (partCount is not (4 or 6))
        {
            return BboxParseResult.Failure("Bounding box must contain 4 or 6 comma-separated values.");
        }

        for (var i = 0; i < partCount; i++)
        {
            if (!double.IsFinite(parts[i]))
            {
                return BboxParseResult.Failure("Bounding box coordinates must be valid numbers.");
            }
        }

        // A 6-value bbox (minx,miny,minz,maxx,maxy,maxz) is spec-legal per OGC API Features
        // Part 1. This 2D feature surface cannot filter on the vertical (minZ/maxZ) component,
        // so use the horizontal coordinates and ignore Z rather than rejecting the request —
        // 3D-aware OGC/ArcGIS clients send 6-element boxes. The horizontal ordinates
        // live at indices 0,1,3,4 in a 6-value box and 0,1,2,3 in a 4-value box.
        var maxLowIndex = partCount == 6 ? 3 : 2; // index of the max-X (or max-lat in NE order)
        var maxHighIndex = partCount == 6 ? 4 : 3; // index of the max-Y (or max-lon in NE order)

        double minX;
        double minY;
        double maxX;
        double maxY;

        if (crsDefinition.AxisOrder == AxisOrder.NorthEast)
        {
            // NE axis order: lat, lon (, z), lat, lon (, z)  →  lat→Y, lon→X
            minX = parts[1];
            minY = parts[0];
            maxX = parts[maxHighIndex];
            maxY = parts[maxLowIndex];
        }
        else
        {
            // Default (EastNorth / CRS84): lon, lat (, z), lon, lat (, z)
            minX = parts[0];
            minY = parts[1];
            maxX = parts[maxLowIndex];
            maxY = parts[maxHighIndex];
        }

        if (minY > maxY)
        {
            return BboxParseResult.Failure("Bounding box minimum latitude must be less than or equal to maximum latitude.");
        }

        if (!crsDefinition.IsGeographic && minX > maxX)
        {
            return BboxParseResult.Failure("Bounding box minimum X must be less than or equal to maximum X for projected CRS.");
        }

        // Validate ALL longitude bounds independently before interpreting a reversed-X
        // (minX > maxX) bbox as an antimeridian crossing. Otherwise an out-of-range west
        // longitude (e.g. minX > 180) would slip through as a "crossing" and build a
        // degenerate envelope returning zero features instead of a 400.
        if (crsDefinition.IsGeographic &&
            (minX < -180 || minX > 180 || maxX < -180 || maxX > 180 || minY < -90 || maxY > 90))
        {
            return BboxParseResult.Failure("Bounding box coordinates are out of valid range.");
        }

        var bbox = new BoundingBox(minX, minY, maxX, maxY);
        return BboxParseResult.Success(bbox);
    }

    private static SpatialFilter CreateBboxSpatialFilter(BoundingBox bbox, int srid)
    {
        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid);
        Geometry geometry;
        if (bbox.MinX <= bbox.MaxX)
        {
            var envelope = new Envelope(bbox.MinX, bbox.MaxX, bbox.MinY, bbox.MaxY);
            geometry = factory.ToGeometry(envelope);
        }
        else
        {
            // Handle anti-meridian crossing by splitting into two envelopes.
            var left = factory.ToGeometry(new Envelope(bbox.MinX, 180, bbox.MinY, bbox.MaxY));
            var right = factory.ToGeometry(new Envelope(-180, bbox.MaxX, bbox.MinY, bbox.MaxY));
            geometry = left is Polygon leftPolygon && right is Polygon rightPolygon
                ? factory.CreateMultiPolygon([leftPolygon, rightPolygon])
                : factory.BuildGeometry([left, right]);
        }

        var (hasZ, hasM) = OgcFeaturesGeometryServices.GetHasZandM(geometry);
        var writer = new GeometryWkbWriter { EmbedsSrid = srid > 0, WritesZ = hasZ, WritesM = hasM };
        var wkb = writer.Write(geometry);

        return new SpatialFilter
        {
            Geometry = wkb,
            Srid = srid,
            SpatialRelationship = SpatialRelationship.Intersects,
            IsSimpleEnvelope = bbox.MinX <= bbox.MaxX,
            AllowEnvelopeOnly = bbox.MinX <= bbox.MaxX,
            EnvelopeMinX = bbox.MinX <= bbox.MaxX ? bbox.MinX : null,
            EnvelopeMinY = bbox.MinX <= bbox.MaxX ? bbox.MinY : null,
            EnvelopeMaxX = bbox.MinX <= bbox.MaxX ? bbox.MaxX : null,
            EnvelopeMaxY = bbox.MinX <= bbox.MaxX ? bbox.MaxY : null,
            AntimeridianSplit = bbox.MinX > bbox.MaxX
        };
    }

    // Reflected filter error text is sanitized through the shared cross-cutting
    // sanitizer so the OGC API Features filter path enforces the same SQL/credential,
    // parser-diagnostic, control-character, and length guarantees as every other
    // protocol adapter (e.g. the GeoServices edit path).
    private static string SanitizeCqlErrorMessage(string exceptionMessage)
        => ErrorMessageSanitizer.Sanitize(exceptionMessage, InvalidCqlSyntaxMessage);

    // Result classes
    private sealed class FilterLanguageResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public string ResolvedLanguage { get; init; } = FilterLangCql2Text;

        public static FilterLanguageResult Success(string resolvedLanguage) => new() { IsSuccess = true, ResolvedLanguage = resolvedLanguage };
        public static FilterLanguageResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class CqlFilterResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public FilterExpression? FilterExpression { get; init; }
        public string? CombinedFilter { get; init; }

        public static CqlFilterResult Success(FilterExpression? filterExpression, string? combinedFilter) => new()
        {
            IsSuccess = true,
            FilterExpression = filterExpression,
            CombinedFilter = combinedFilter
        };
        public static CqlFilterResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class CombinedFilterResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public string? CombinedFilter { get; init; }

        public static CombinedFilterResult Success(string? combinedFilter) => new() { IsSuccess = true, CombinedFilter = combinedFilter };
        public static CombinedFilterResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class QueryableValueResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public string Literal { get; init; } = string.Empty;

        public static QueryableValueResult Success(string literal) => new() { IsSuccess = true, Literal = literal };
        public static QueryableValueResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class BboxParseResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public BoundingBox? BoundingBox { get; init; }

        public static BboxParseResult Success(BoundingBox? boundingBox) => new() { IsSuccess = true, BoundingBox = boundingBox };
        public static BboxParseResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class BboxFilterResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public SpatialFilter? SpatialFilter { get; init; }

        public static BboxFilterResult Success(SpatialFilter? spatialFilter) => new() { IsSuccess = true, SpatialFilter = spatialFilter };
        public static BboxFilterResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private sealed class TemporalFilterResult
    {
        public bool IsSuccess { get; init; }
        public string? ErrorMessage { get; init; }
        public TemporalFilter? TemporalFilter { get; init; }

        public static TemporalFilterResult Success(TemporalFilter? temporalFilter) => new() { IsSuccess = true, TemporalFilter = temporalFilter };
        public static TemporalFilterResult Failure(string errorMessage) => new() { IsSuccess = false, ErrorMessage = errorMessage };
    }

    private static partial class FilterLog
    {
        [LoggerMessage(EventId = 5471, Level = LogLevel.Warning,
            Message = "Filter processing failed with an unexpected exception")]
        public static partial void FilterProcessingFailed(ILogger logger, Exception exception);
    }
}
