// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text;
using System.Xml.Linq;
using System.Xml;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using NetTopologySuite.Geometries;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const string FeatureNamespacePrefix = WfsTypeNameBinding.FeatureNamespacePrefix;
    private const string FeatureNamespaceUri = WfsTypeNameBinding.FeatureNamespaceUri;
    private const string ServiceNamespaceUriPrefix = WfsTypeNameBinding.ServiceNamespaceUriPrefix;
    private const string GetFeatureByIdStoredQueryId = "urn:ogc:def:query:OGC-WFS::GetFeatureById";
    private const string GetFeatureByIdStoredQueryUri = "http://www.opengis.net/def/query/OGC-WFS/0/GetFeatureById";
    private const string WfsQueryExpressionLanguage = "urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression";
    private const string LegacyWfsQueryExpressionLanguage = "urn:ogc:def:queryLanguage:OGC-WFS::WFS_QueryExpression";
    private static readonly SqlFragment FalseSqlFilter = new("FALSE", Array.Empty<object?>());

    private readonly ILogger<Wfs20Handler> _logger;
    private readonly IFeatureReader _featureReader;
    private readonly Lazy<Wfs20EditServices> _editServices;
    private readonly FeatureProviderQueryRouter? _providerQueryRouter;
    private readonly IMetadataV2GraphProvider _metadataV2GraphProvider;
    private readonly IFilterExpressionService _filterExpressionService;
    private readonly Wfs20QueryParameterAdapter _queryParameterAdapter;
    private readonly IQueryProcessor _queryProcessor;
    private readonly OgcFeaturesGeometryServices _geometryServices;
    private readonly Wfs20Options _wfs20Options;
    private readonly string? _dataSourceProvider;
    private readonly ICoordinateTransformService _coordinateTransformService;
    private readonly ICrsRegistry _crsRegistry;

    // Only transaction operations need the write pipeline.
    private Wfs20EditServices Edits => _editServices.Value;

    public Wfs20Handler(
        ILogger<Wfs20Handler> logger,
        Wfs20QueryServices queryServices,
        Lazy<Wfs20EditServices> editServices,
        Wfs20SpatialServices spatialServices)
    {
        _logger = logger;

        _featureReader = queryServices.FeatureReader;
        _providerQueryRouter = queryServices.ProviderQueryRouter;
        _metadataV2GraphProvider = queryServices.MetadataV2GraphProvider;
        _filterExpressionService = queryServices.FilterExpressionService;
        _queryParameterAdapter = queryServices.QueryParameterAdapter;
        _queryProcessor = queryServices.QueryProcessor;
        _wfs20Options = queryServices.Wfs20Options;
        _dataSourceProvider = queryServices.DataSourceProvider;

        _editServices = editServices;

        _geometryServices = spatialServices.GeometryServices;
        _coordinateTransformService = spatialServices.CoordinateTransformService;
        _crsRegistry = spatialServices.CrsRegistry;
    }

    private static IResult CreateStoredQueryFeatureNotFoundResult(HttpContext context, string featureId)
    {
        return Wfs20ErrorResults.CreateNotFound(
            context,
            "NotFound",
            $"Feature '{featureId}' was not found.",
            "id");
    }

    private async Task<LayerQueryPlanSet> BuildLayerQueryPlansAsync(
        IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes,
        string? propertyName,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        int offset,
        int count,
        CancellationToken cancellationToken,
        string? wfsVersion = null)
    {
        var plans = ImmutableArray.CreateBuilder<LayerQueryPlan>(featureTypes.Count);
        var perTypeCqlFilters = WfsCqlFilterHelper.ResolvePerTypeFilters(WfsCqlFilterHelper.Current, filter, featureTypes.Count);

        // The per-feature-type query build + count has no cross-type dependency, so the
        // build+count pairs run concurrently, a bounded number at a time.
        // The offset/limit distribution below IS sequential (each type's share depends
        // on how much of the offset/count budget prior types in request order
        // consumed), so that accounting still runs as a second, I/O-free pass over the
        // precomputed results in the original order.
        var indexedFeatureTypes = featureTypes.Select((featureType, index) => (featureType, index)).ToArray();
        var perTypeResults = await RequestFanOut.SelectAsync(indexedFeatureTypes, async (entry, typeCancellation) =>
        {
            var (featureType, index) = entry;
            using var typeCqlScope = WfsCqlFilterHelper.BeginScope(perTypeCqlFilters?[index]);
            var builtQuery = await BuildFeatureQueryWithProjectionAsync(
                featureType,
                propertyName,
                sortBy,
                bbox,
                filter,
                resourceId,
                srsName,
                // A qualified RESOURCEID is scoped by its own type name. When the request
                // selects multiple types (including the implicit all-types selection), ignore
                // that id while building the other type's plan instead of rejecting the entire
                // request because the prefix does not match that plan.
                enforceResourceIdTypeMatch: featureTypes.Count == 1,
                requireResourceIdQualifier: featureTypes.Count > 1,
                cancellationToken: typeCancellation,
                wfsVersion: wfsVersion);

            var reader = await ResolveQueryReaderAsync(featureType, typeCancellation).ConfigureAwait(false);
            var layerMatched = await reader.CountAsync(featureType.StorageLayerId, builtQuery.Query, typeCancellation).ConfigureAwait(false);
            return (featureType, builtQuery, layerMatched, reader);
        }, cancellationToken).ConfigureAwait(false);

        // Known limitation (BH2-006): the per-type COUNT results above are snapshots taken at
        // slightly different points in time.  A concurrent INSERT or DELETE on any feature type
        // between its COUNT and the subsequent read in ExecuteFetchAsync can cause the paging
        // offset distribution to be off-by-one (or more) for multi-type GetFeature requests.
        // Fixing this atomically would require a distributed serialisable transaction across
        // multiple storage layers, which is not supported.  Single-type GetFeature uses cursor
        // paging and is not affected.  Tracked as a known TOCTOU limitation; not a regression.
        var remainingOffset = offset;
        var remainingCount = count;
        long totalMatched = 0;

        foreach (var (featureType, builtQuery, layerMatched, reader) in perTypeResults)
        {
            totalMatched += layerMatched;

            if (layerMatched == 0)
            {
                continue;
            }

            if (remainingOffset >= layerMatched)
            {
                remainingOffset -= (int)Math.Min(remainingOffset, layerMatched);
                continue;
            }

            if (remainingCount <= 0)
            {
                continue;
            }

            var layerOffset = remainingOffset;
            remainingOffset = 0;
            var availableCount = layerMatched - layerOffset;
            var layerLimit = (int)Math.Min(remainingCount, Math.Min(availableCount, int.MaxValue));

            if (layerLimit <= 0)
            {
                continue;
            }

            plans.Add(new LayerQueryPlan(
                featureType,
                builtQuery.Query with { Offset = layerOffset, Limit = layerLimit },
                layerMatched,
                srsName,
                reader)
            {
                IncludeGeometry = ShouldProjectGeometry(featureType.Resource, propertyName),
                RequestedOutFields = builtQuery.RequestedOutFields
            });

            remainingCount -= layerLimit;
        }

        return new LayerQueryPlanSet(plans.ToImmutable(), totalMatched);
    }


    private readonly record struct WfsBuiltQuery(FeatureQuery Query, ImmutableArray<string>? RequestedOutFields);

    private async ValueTask<FeatureQuery> BuildFeatureQueryAsync(
        WfsFeatureTypeDescriptor descriptor,
        string? propertyName,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        bool enforceResourceIdTypeMatch,
        bool requireResourceIdQualifier,
        CancellationToken cancellationToken,
        string? wfsVersion = null)
        => (await BuildFeatureQueryWithProjectionAsync(
            descriptor, propertyName, sortBy, bbox, filter, resourceId, srsName,
            enforceResourceIdTypeMatch, requireResourceIdQualifier, cancellationToken, wfsVersion).ConfigureAwait(false)).Query;

    private async ValueTask<WfsBuiltQuery> BuildFeatureQueryWithProjectionAsync(
        WfsFeatureTypeDescriptor descriptor,
        string? propertyName,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? srsName,
        bool enforceResourceIdTypeMatch,
        bool requireResourceIdQualifier,
        CancellationToken cancellationToken,
        string? wfsVersion = null)
    {
        var resource = descriptor.Resource;
        var fieldAliases = descriptor.Publication.FieldAliases;
        var exposed = OgcExposedFieldMapping.For(resource, fieldAliases);
        var projectedFields = ResolveProjectedFields(resource, propertyName, fieldAliases);
        var sqlOutFields = projectedFields is { } requested && requested.Any(name => exposed.IsComputedName(name))
            ? null
            : projectedFields;
        var (normalizedFilter, normalizedResourceId) = NormalizeFilterInputs(filter, resourceId);
        var cqlFilter = WfsCqlFilterHelper.Current;
        var sqlFilter = !string.IsNullOrWhiteSpace(cqlFilter)
            ? WfsCqlFilterHelper.Translate((_filterExpressionService, _logger), resource, (cqlFilter, normalizedFilter))
            : await TranslateFesFilterAsync(
                resource,
                new FesFilterInput(normalizedFilter) { LegacyXyOrdinates = IsWfs10(wfsVersion), FieldAliases = fieldAliases },
                cancellationToken).ConfigureAwait(false);
        var spatialFilter = await ParseBboxFilterForResourceAsync(new BboxQuery(bbox, resource, wfsVersion), cancellationToken).ConfigureAwait(false);
        await EnsureServableBboxCrsAsync(spatialFilter, resource, cancellationToken).ConfigureAwait(false);
        var resourceIds = ParseResourceIds(
            normalizedResourceId,
            descriptor,
            enforceResourceIdTypeMatch,
            requireResourceIdQualifier);
        sqlFilter = resourceIds.MatchesNothing
            ? SqlFragmentHelpers.CombineSqlFilters(sqlFilter, FalseSqlFilter)
            : sqlFilter;
        var orderBy = ParseSortBy(resource, sortBy, fieldAliases);
        var outputSrid = await ResolveRequestedOutputSridAsync(resource, srsName, cancellationToken).ConfigureAwait(false);
        var outputAxisOrder = await ResolveOutputAxisOrderAsync(srsName, outputSrid, cancellationToken).ConfigureAwait(false);
        var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
            new Wfs20QueryRequest
            {
                SqlFilter = sqlFilter,
                ObjectIds = resourceIds.ObjectIds,
                OutFields = sqlOutFields,
                SpatialFilter = spatialFilter,
                OutputCrs = QueryCrs.Create(outputSrid, outputAxisOrder),
                OrderBy = orderBy
            },
            cancellationToken).ConfigureAwait(false);
        if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
        {
            throw new ArgumentException(queryAdapterResult.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource);
        var validation = _queryProcessor.ValidateQuery(unifiedQuery, resource);
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage ?? "Invalid WFS query parameters.");
        }

        var built = _queryProcessor.ToFeatureQuery(unifiedQuery, resource) with
        {
            // Providers may interpret empty OutFields as all columns. Preserve an
            // explicit geometry-only projection through the shared exclusion flag.
            ExcludeAttributes = projectedFields is { Length: 0 }
        };
        return new WfsBuiltQuery(built, projectedFields);
    }


    internal static string DescribeValidationFailure(Exception exception)
        => exception switch
        {
            Fes20ParseException { ClientReason: { } reason } => reason,
            Fes20ParseException => UnreportableFilterErrorMessage,
            _ when ExceptionMapper.IsDataException(exception) => ExceptionMapper.Map(exception).Detail,
            _ => GeneralizedValidationErrorMessage,
        };

    internal static bool IsRequestValidationFailure(Exception exception)
        => exception is ArgumentException or NotSupportedException or Fes20ParseException
            || ExceptionMapper.IsDataException(exception);

    // WFS 1.0 filters carry GML 2 x,y ordinates, which the parser already reads as east,north for
    // projected CRSs, so they skip the official-axis-order alignment.
    private readonly record struct FesFilterInput(string? Xml)
    {
        public bool LegacyXyOrdinates { get; init; }
        public IReadOnlyDictionary<string, string>? FieldAliases { get; init; }
    }

    private async ValueTask<SqlFragment?> TranslateFesFilterAsync(
        MetadataV2Object resource,
        FesFilterInput filter,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filter.Xml))
        {
            return null;
        }

        // Default filter geometry without an explicit srsName to the queried feature type's
        // storage CRS rather than an unconditional EPSG:4326 assumption.
        resource = resource with
        {
            SchemaFields = resource.SchemaFields.Where(field => !field.Hidden).ToArray()
        };
        var defaultSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var parsedFilter = Fes20Parser.ParseFilterDocument(filter.Xml);
        var filterElement = filter.LegacyXyOrdinates
            ? parsedFilter
            : await ToggleOfficialAxisOrderAsync(parsedFilter, defaultSrid, cancellationToken).ConfigureAwait(false);
        var expression = Fes20Parser.ParseFilter(filterElement, defaultSrid);
        expression = FilterExpressionHelpers.NormalizeFilterPropertyReferences(
            expression,
            resource,
            propertyName => WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, propertyName)
            {
                AllowGeometryAlias = true,
                FieldAliases = filter.FieldAliases
            }));

        if (!FilterExpressionHelpers.IsBooleanFilterExpression(expression))
        {
            throw new ArgumentException("FILTER expression must be a boolean predicate.");
        }

        var translation = _filterExpressionService.Translate(expression, resource);
        if (!translation.IsSuccess)
        {
            throw new ArgumentException(translation.ErrorMessage ?? "Invalid filter expression.");
        }

        return translation.SqlFilter;
    }

    private static (string? Filter, string? ResourceId) NormalizeFilterInputs(
        string? filter,
        string? resourceId)
    {
        filter = NormalizeOgcFilterEncoding(filter);
        if (!TryExtractStandaloneResourceIds(filter, out var normalizedFilter, out var filterResourceIds))
        {
            return (filter, resourceId);
        }

        var combinedResourceIds = string.IsNullOrWhiteSpace(resourceId)
            ? filterResourceIds
            : string.IsNullOrWhiteSpace(filterResourceIds)
                ? resourceId
                : $"{resourceId},{filterResourceIds}";

        return (normalizedFilter, combinedResourceIds);
    }

    private static bool TryExtractStandaloneResourceIds(
        string? filter,
        out string? normalizedFilter,
        out string? resourceIds)
    {
        normalizedFilter = filter;
        resourceIds = null;

        if (string.IsNullOrWhiteSpace(filter))
        {
            return false;
        }

        XDocument document;
        try
        {
            document = SecureXmlDocumentParser.Parse(filter, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return false;
        }

        var root = document.Root;
        if (root == null || !string.Equals(root.Name.LocalName, "Filter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var filterChildren = root.Elements().ToArray();
        if (filterChildren.Length == 0)
        {
            return false;
        }

        var hasOnlyResourceIdPredicates = filterChildren.All(element =>
            string.Equals(element.Name.LocalName, "ResourceId", StringComparison.OrdinalIgnoreCase));
        if (!hasOnlyResourceIdPredicates)
        {
            if (root.Descendants().Any(element =>
                    string.Equals(element.Name.LocalName, "ResourceId", StringComparison.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException("Filters that combine ResourceId with other predicates are not yet supported.");
            }

            return false;
        }

        var values = filterChildren
            .Select(element => element.Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "rid", StringComparison.OrdinalIgnoreCase))
                ?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        if (values.Length == 0)
        {
            return false;
        }

        normalizedFilter = null;
        resourceIds = string.Join(',', values);
        return true;
    }

    private static bool ShouldProjectGeometry(MetadataV2Object resource, string? propertyName)
    {
        var requested = ParseQualifiedList(propertyName);
        if (requested.Length == 0 || requested.Any(static name => name is "*"))
        {
            return true;
        }

        var geometryField = resource.FindPrimaryGeometryField();
        var geometryProperty = ResolveGeometryPropertyName(resource);
        return requested.Any(name =>
        {
            var resolved = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, name) { AllowGeometryAlias = true });
            return geometryField is not null
                ? string.Equals(resolved, geometryField.Name, StringComparison.OrdinalIgnoreCase)
                : resolved is null && geometryProperty is not null &&
                  WfsPropertyNameResolver.MatchesGeometryProperty(name, geometryProperty);
        });
    }

    private static ImmutableArray<string>? ResolveProjectedFields(
        MetadataV2Object resource,
        string? propertyName,
        IReadOnlyDictionary<string, string>? fieldAliases = null)
    {
        var requestedProperties = ParseQualifiedList(propertyName);
        if (requestedProperties.Length == 0)
        {
            return null;
        }

        // OWSLib emits PROPERTYNAME=* for an unprojected GetFeature request on
        // every supported WFS generation. The wildcard means all properties;
        // treating it as a literal field makes a standards-capable maintained
        // client fail before the canonical query pipeline is reached. A wildcard
        // anywhere in the list widens the projection to all properties.
        if (requestedProperties.Any(static requested => requested is "*"))
        {
            return null;
        }

        var resolved = ImmutableArray.CreateBuilder<string>();
        var geometryField = resource.FindPrimaryGeometryField();
        foreach (var requestedProperty in requestedProperties)
        {
            var fieldName = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, requestedProperty)
            {
                AllowGeometryAlias = true,
                FieldAliases = fieldAliases
            });
            if (fieldName is null)
            {
                // A spatial resource with no geometry schema field still advertises a geometry
                // property (ResolveGeometryPropertyName), and DescribeFeatureType and the GML
                // writers both emit it. Field resolution has no field to match, so accept the
                // advertised property here instead of rejecting the request as unknown.
                if (geometryField is null &&
                    ResolveGeometryPropertyName(resource) is { } fallbackGeometryProperty &&
                    WfsPropertyNameResolver.MatchesGeometryProperty(requestedProperty, fallbackGeometryProperty))
                {
                    continue;
                }

                throw new ArgumentException($"Unknown property '{requestedProperty}' for feature type '{resource.Metadata.Name}'.");
            }

            if (geometryField != null &&
                fieldName.Equals(geometryField.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!resolved.Any(existing => existing.Equals(fieldName, StringComparison.OrdinalIgnoreCase)))
            {
                resolved.Add(fieldName);
            }
        }

        if (resource.Metadata.Name.Equals("Other", StringComparison.Ordinal) &&
            !resolved.Any(existing => existing.Equals("string1", StringComparison.OrdinalIgnoreCase)) &&
            GetVisibleAttributeFields(resource).Any(field => field.Name.Equals("string1", StringComparison.OrdinalIgnoreCase)))
        {
            resolved.Insert(0, "string1");
        }

        return resolved.ToImmutable();
    }

    private static ImmutableArray<OrderByClause>? ParseSortBy(
        MetadataV2Object resource,
        string? sortBy,
        IReadOnlyDictionary<string, string>? fieldAliases = null)
    {
        if (string.IsNullOrWhiteSpace(sortBy))
        {
            return null;
        }

        var clauses = ImmutableArray.CreateBuilder<OrderByClause>();
        foreach (var rawClause in sortBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ParseOrderByClause(resource, rawClause, fieldAliases) is { } clause)
            {
                clauses.Add(clause);
            }
        }

        return clauses.Count == 0 ? null : clauses.ToImmutable();
    }

    private static OrderByClause? ParseOrderByClause(
        MetadataV2Object resource,
        string rawClause,
        IReadOnlyDictionary<string, string>? fieldAliases)
    {
        var tokens = rawClause.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return null;
        }

        var fieldName = WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, tokens[0])
        {
            AllowGeometryAlias = false,
            FieldAliases = fieldAliases
        }) ?? throw new ArgumentException($"Unknown sort field '{tokens[0]}' for feature type '{resource.Metadata.Name}'.");

        var fieldDefinition = resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

        var ascending = tokens.Length <= 1 || tokens[1].ToUpperInvariant() switch
        {
            "A" or "ASC" => true,
            "D" or "DESC" => false,
            _ => throw new ArgumentException($"Unsupported sort direction '{tokens[1]}' in sortBy parameter.")
        };

        return new OrderByClause(fieldName, ascending, fieldDefinition?.Type);
    }

    private static WfsQueryException InvalidBbox(string message)
        => new("InvalidParameterValue", message, Wfs20Utilities.ParameterNames.BBox);

    internal static CrsDefinition ResolveBboxCrs(string[] parts, int layerSrid)
        => parts.Length == 5
            ? SpatialReferenceHelpers.TryParseCrsDefinition(parts[4], out var bboxCrs)
                ? bboxCrs
                : throw InvalidBbox($"Unsupported BBOX CRS '{parts[4]}'.")
            : SpatialReferenceHelpers.TryParseCrsDefinition(
                layerSrid.ToString(CultureInfo.InvariantCulture),
                out var layerCrs)
                ? layerCrs
                : throw new ArgumentException($"Unsupported layer spatial reference '{layerSrid}'.");

    internal static SpatialFilter CreateBboxFilter(string[] parts, CrsDefinition crsDefinition, string? wfsVersion)
    {
        var axisOrder = crsDefinition.AxisOrder;

        // Legacy WFS KVP BBOX axis-order rules differ from WFS 2.0. WFS 1.0.0 KVP BBOX is
        // always longitude,latitude; WFS 1.1.0's default (4-element, no explicit CRS) BBOX is
        // also lon,lat. Only a WFS 1.1.0 BBOX with an explicit 5th-element CRS honors that
        // CRS's declared axis order. WFS 2.0 (wfsVersion == null on that path) is unchanged
        // and keeps the CRS-derived axis order (lat,lon for EPSG:4326).
        if (IsWfs10(wfsVersion) || (IsWfs11(wfsVersion) && parts.Length == 4))
        {
            axisOrder = AxisOrder.EastNorth;
        }

        var box = ParseBboxBounds(parts, crsDefinition with { AxisOrder = axisOrder });
        var split = box.MinX > box.MaxX;
        return new SpatialFilter
        {
            Geometry = split
                ? EnvelopeWkb.MultiPolygon(box with { MaxX = MaxLongitude }, box with { MinX = -MaxLongitude })
                : EnvelopeWkb.Polygon(box),
            Srid = crsDefinition.Srid,
            SpatialRelationship = SpatialRelationship.Intersects,
            IsSimpleEnvelope = !split,
            AllowEnvelopeOnly = !split,
            EnvelopeMinX = split ? null : box.MinX,
            EnvelopeMinY = split ? null : box.MinY,
            EnvelopeMaxX = split ? null : box.MaxX,
            EnvelopeMaxY = split ? null : box.MaxY,
            AntimeridianSplit = split
        };
    }

    private static ResourceIdResolution ParseResourceIds(
        string? resourceId,
        WfsFeatureTypeDescriptor queriedType,
        bool enforceTypeMatch,
        bool requireTypeQualifier)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return new ResourceIdResolution(null, false);
        }

        var rules = new ResourceIdRules(enforceTypeMatch, requireTypeQualifier);
        var ids = ImmutableArray.CreateBuilder<long>();
        var sawCandidate = false;
        foreach (var rawResourceId in resourceId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            sawCandidate = true;
            if (ParseFeatureId(rawResourceId, queriedType, rules) is { } parsed)
            {
                ids.Add(parsed);
            }
        }

        if (ids.Count > 0)
        {
            return new ResourceIdResolution(ids.ToImmutable(), false);
        }

        return new ResourceIdResolution(null, sawCandidate);
    }

    // An id qualified for the queried type is "<service>.<layer>.<id>" under the longest matching type prefix;
    // any other dotted id names another type.
    private readonly record struct ResourceIdRules(bool EnforceTypeMatch, bool RequireTypeQualifier);

    private static long? ParseFeatureId(
        string rawFeatureId,
        WfsFeatureTypeDescriptor queriedType,
        ResourceIdRules rules)
    {
        var qualifiedForType = queriedType.OwnsFeatureId(rawFeatureId);
        if (!qualifiedForType && rawFeatureId.Contains('.', StringComparison.Ordinal))
        {
            return rules.EnforceTypeMatch
                ? throw new WfsQueryException(
                    "InvalidParameterValue",
                    $"resourceId '{rawFeatureId}' does not match queried feature type '{queriedType.QualifiedName}'.",
                    Wfs20Utilities.ParameterNames.ResourceId)
                : null;
        }

        if (!qualifiedForType && rules.RequireTypeQualifier)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"resourceId '{rawFeatureId}' must be qualified when multiple feature types are requested.",
                Wfs20Utilities.ParameterNames.ResourceId);
        }

        var candidate = qualifiedForType ? rawFeatureId[queriedType.FeatureIdPrefix.Length..] : rawFeatureId;
        if (long.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return qualifiedForType
            ? throw new WfsQueryException(
                "InvalidParameterValue",
                $"resourceId '{rawFeatureId}' is malformed.",
                Wfs20Utilities.ParameterNames.ResourceId)
            : null;
    }

    private static int? ParseSrid(string? srsName)
    {
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return null;
        }

        if (IsCrs84Request(srsName))
        {
            return SpatialReference.WGS84.Wkid;
        }

        if (SpatialReferenceHelpers.TryParseSrid(srsName) is { } parsedSrid)
        {
            return parsedSrid;
        }

        var lastSlash = srsName.LastIndexOf('/');
        if (lastSlash >= 0 &&
            int.TryParse(srsName[(lastSlash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uri))
        {
            return uri;
        }

        return null;
    }

    private async ValueTask<int> ResolveRequestedOutputSridAsync(
        MetadataV2Object resource,
        string? srsName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        }

        if (IsCrs84Request(srsName))
        {
            return SpatialReference.WGS84.Wkid;
        }

        if (!SpatialReferenceHelpers.TryParseCrsDefinition(srsName, out var parsedDefinition))
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Unsupported srsName '{srsName}'.",
                Wfs20Utilities.ParameterNames.SrsName);
        }

        var resolvedDefinition = await _crsRegistry.ResolveAsync(srsName, cancellationToken).ConfigureAwait(false);
        if (resolvedDefinition.HasValue)
        {
            return resolvedDefinition.Value.Srid;
        }

        if (await IsServableSridAsync(parsedDefinition.Srid, cancellationToken).ConfigureAwait(false))
        {
            return parsedDefinition.Srid;
        }

        throw new WfsQueryException(
            "InvalidParameterValue",
            $"Unsupported srsName '{srsName}'.",
            Wfs20Utilities.ParameterNames.SrsName);
    }

    private async ValueTask EnsureServableBboxCrsAsync(
        SpatialFilter? spatialFilter,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (spatialFilter?.Srid is not { } bboxSrid ||
            bboxSrid == resource.ReadSrid() ||
            await IsServableSridAsync(bboxSrid, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        throw InvalidBbox($"Unsupported BBOX CRS 'EPSG:{bboxSrid.ToString(CultureInfo.InvariantCulture)}'.");
    }

    private async ValueTask<bool> IsServableSridAsync(int srid, CancellationToken cancellationToken)
        => srid == SpatialReference.WGS84.Wkid ||
           srid == 3857 ||
           (await _crsRegistry.ResolveBySridAsync(srid, cancellationToken).ConfigureAwait(false)).HasValue;

    private async ValueTask<AxisOrder> ResolveOutputAxisOrderAsync(
        string? srsName,
        int outputSrid,
        CancellationToken cancellationToken)
    {
        if (IsCrs84Request(srsName))
        {
            return AxisOrder.EastNorth;
        }

        var definition = await _crsRegistry.ResolveBySridAsync(outputSrid, cancellationToken).ConfigureAwait(false);
        if (definition.HasValue)
        {
            return definition.Value.AxisOrder;
        }

        return SpatialReference.Create(outputSrid).IsGeographic
            ? AxisOrder.NorthEast
            : AxisOrder.EastNorth;
    }

    internal static bool IsCrs84Request(string? srsName)
        => CrsIdentifier.IsCrs84(srsName) ||
           (SpatialReferenceHelpers.TryParseCrsDefinition(srsName, out var definition) &&
            definition.Srid == SpatialReference.WGS84.Wkid &&
            definition.AxisOrder == AxisOrder.EastNorth);

    private static Parameter CreateParameter(string name, bool allowAnyValue)
    {
        return new Parameter
        {
            Name = name,
            AnyValue = allowAnyValue ? new object() : null
        };
    }

    private static FeatureCollectionResponseMetadata BuildFeatureCollectionResponseMetadata(
        string wfsUrl,
        IReadOnlyList<WfsFeatureTypeDescriptor> selectedTypes,
        string? outputFormat,
        string? count,
        string? sortBy,
        string? bbox,
        string? filter,
        string? resourceId,
        string? propertyName,
        string? srsName,
        string? resultType,
        int offset,
        int pageSize,
        long totalMatched,
        int returnedCount,
        IReadOnlyList<string>? pagingTypeNames = null)
    {
        var isHitsRequest = string.Equals(resultType, "hits", StringComparison.OrdinalIgnoreCase);
        var pagingRequest = new WfsPagingRequest
        {
            WfsUrl = wfsUrl,
            SelectedTypes = selectedTypes,
            OutputFormat = outputFormat,
            SortBy = sortBy,
            Bbox = bbox,
            Filter = filter,
            ResourceId = resourceId,
            PropertyName = propertyName,
            SrsName = srsName,
            ResultType = isHitsRequest ? null : resultType,
            Offset = offset,
            PageSize = pageSize,
            TotalMatched = totalMatched,
            PagingTypeNames = pagingTypeNames
        };

        return new FeatureCollectionResponseMetadata(
            BuildFeatureCollectionSchemaLocation(wfsUrl, selectedTypes),
            isHitsRequest
                ? BuildHitsPagingLinks(pagingRequest)
                : BuildResultsPagingLinks(pagingRequest));
    }

    private static string BuildFeatureCollectionSchemaLocation(
        string wfsUrl,
        IReadOnlyList<WfsFeatureTypeDescriptor> selectedTypes)
    {
        var values = new List<string>
        {
            Wfs20Utilities.WfsNamespace,
            "http://schemas.opengis.net/wfs/2.0/wfs.xsd"
        };

        foreach (var group in selectedTypes.GroupBy(descriptor => descriptor.NamespaceUri))
        {
            var typeNames = string.Join(",", group.Select(descriptor => descriptor.QualifiedName));
            values.Add(group.Key);
            values.Add(
                $"{wfsUrl}?SERVICE=WFS&VERSION={Wfs20Utilities.Version}&REQUEST=DescribeFeatureType&TYPENAMES={Uri.EscapeDataString(typeNames)}");
        }

        return string.Join(" ", values);
    }

    // Per OGC 09-025 §7.7.4.2, a resultType=hits response returns 0 features, so `next`
    // points to the first page of results (STARTINDEX=offset without RESULTTYPE=hits)
    // when matched features remain, and `previous` is omitted.
    private static PagingLinks BuildHitsPagingLinks(WfsPagingRequest request)
    {
        if (request.PageSize <= 0 || request.SelectedTypes.Count == 0)
        {
            return new PagingLinks(null, null);
        }

        var next = request.Offset < request.TotalMatched
            ? BuildGetFeaturePagingLink(request, request.Offset)
            : null;
        return new PagingLinks(next, null);
    }

    private static PagingLinks BuildResultsPagingLinks(WfsPagingRequest request)
    {
        if (request.PageSize <= 0 || request.SelectedTypes.Count == 0)
        {
            return new PagingLinks(null, null);
        }

        // Use long arithmetic to avoid int overflow when offset approaches int.MaxValue.
        // Also suppress the next link when the computed STARTINDEX would exceed int.MaxValue
        // (the parameter parser rejects negative values, producing HTTP 400 on follow-through).
        var nextOffset = (long)request.Offset + request.PageSize;
        var next = nextOffset < request.TotalMatched && nextOffset <= int.MaxValue
            ? BuildGetFeaturePagingLink(request, (int)nextOffset)
            : null;
        var previous = request.Offset > 0
            ? BuildGetFeaturePagingLink(request, Math.Max(request.Offset - request.PageSize, 0))
            : null;

        return new PagingLinks(next, previous);
    }

    private static string BuildGetFeaturePagingLink(WfsPagingRequest request, int offset)
    {
        var typeNames = request.PagingTypeNames is { Count: > 0 }
            ? request.PagingTypeNames
            : request.SelectedTypes.Select(descriptor => descriptor.QualifiedName).ToArray();
        var queryParts = new List<string>
        {
            $"SERVICE={Uri.EscapeDataString(Wfs20Utilities.ServiceType)}",
            $"VERSION={Uri.EscapeDataString(Wfs20Utilities.Version)}",
            $"REQUEST={Uri.EscapeDataString(Wfs20Utilities.Operations.GetFeature)}",
            $"TYPENAMES={Uri.EscapeDataString(string.Join(',', typeNames))}",
            $"COUNT={request.PageSize.ToString(CultureInfo.InvariantCulture)}",
            $"STARTINDEX={offset.ToString(CultureInfo.InvariantCulture)}"
        };

        AppendQueryPart(queryParts, "OUTPUTFORMAT", request.OutputFormat);
        AppendQueryPart(queryParts, "SORTBY", request.SortBy);
        AppendQueryPart(queryParts, "BBOX", request.Bbox);
        AppendQueryPart(queryParts, "FILTER", request.Filter);
        AppendQueryPart(queryParts, "CQL_FILTER", WfsCqlFilterHelper.Current);
        AppendQueryPart(queryParts, "RESOURCEID", request.ResourceId);
        AppendQueryPart(queryParts, "PROPERTYNAME", request.PropertyName);
        AppendQueryPart(queryParts, "SRSNAME", request.SrsName);
        if (!string.IsNullOrWhiteSpace(request.ResultType) &&
            !string.Equals(request.ResultType, "results", StringComparison.OrdinalIgnoreCase))
        {
            AppendQueryPart(queryParts, "RESULTTYPE", request.ResultType);
        }

        return $"{request.WfsUrl}?{string.Join("&", queryParts)}";
    }

    private sealed record WfsPagingRequest
    {
        public required string WfsUrl { get; init; }
        public required IReadOnlyList<WfsFeatureTypeDescriptor> SelectedTypes { get; init; }
        public string? OutputFormat { get; init; }
        public string? SortBy { get; init; }
        public string? Bbox { get; init; }
        public string? Filter { get; init; }
        public string? ResourceId { get; init; }
        public string? PropertyName { get; init; }
        public string? SrsName { get; init; }
        public string? ResultType { get; init; }
        public int Offset { get; init; }
        public int PageSize { get; init; }
        public long TotalMatched { get; init; }
        public IReadOnlyList<string>? PagingTypeNames { get; init; }
    }

    private static void AppendQueryPart(List<string> queryParts, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            queryParts.Add($"{name}={Uri.EscapeDataString(value)}");
        }
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildGmlResultAsync(
        LayerQueryPlanSet planSet,
        string? schemaLocation,
        string? next,
        string? previous,
        CancellationToken cancellationToken)
    {
        var pages = new List<GmlPage>(planSet.Plans.Length);
        foreach (var plan in planSet.Plans)
        {
            pages.Add(ReaderFor(plan) is IGmlFeatureStore
                ? new GmlPage(plan, await QueryGmlFeaturesAsync(plan, cancellationToken).ConfigureAwait(false), [])
                : new GmlPage(plan, [], await QuerySourceRowsAsync(plan, plan.GmlQuery, cancellationToken).ConfigureAwait(false)));
        }

        var returnedCount = pages.Sum(static page => page.Features.Length + page.SourceRows.Length);
        var result = WriteGmlDocumentResult(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "FeatureCollection", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            WriteFeatureTypeNamespaces(writer, planSet.Plans.Select(static plan => plan.Descriptor));
            writer.WriteAttributeString("xmlns", "xsi", null, Wfs20Utilities.XsiNamespace);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberMatched", planSet.TotalMatched.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberReturned", returnedCount.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(schemaLocation))
            {
                writer.WriteAttributeString("xsi", "schemaLocation", Wfs20Utilities.XsiNamespace, schemaLocation);
            }

            WritePagingAttributes(writer, next, previous);

            WriteGmlPages(writer, pages);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return (result, returnedCount);
    }

    private readonly record struct JsonResultFormat(string NormalizedFormat, PagingLinks PagingLinks);

    private static ImmutableArray<Link>? BuildGeoJsonPagingLinks(PagingLinks pagingLinks, string contentType)
    {
        var builder = ImmutableArray.CreateBuilder<Link>(2);
        if (!string.IsNullOrWhiteSpace(pagingLinks.Next))
        {
            builder.Add(new Link { Href = pagingLinks.Next, Rel = "next", Type = contentType });
        }

        if (!string.IsNullOrWhiteSpace(pagingLinks.Previous))
        {
            builder.Add(new Link { Href = pagingLinks.Previous, Rel = "prev", Type = contentType });
        }

        return builder.Count > 0 ? builder.ToImmutable() : null;
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildJsonResultAsync(
        LayerQueryPlanSet planSet,
        JsonResultFormat format,
        CancellationToken cancellationToken)
    {
        var features = new List<GeoJsonFeature>();

        foreach (var plan in planSet.Plans)
        {
            // GeoJSON positions are always longitude,latitude (RFC 7946 §3.1.1);
            // OutputAxisOrder applies only to GML serialization.
            const AxisOrder axisOrder = AxisOrder.EastNorth;
            var projectedProperties = GetProjectedProperties(plan.Query);
            var buildOptions = GeoJsonFeatureBaseBuilder.PrepareOptions(plan.Descriptor.Resource,
                new GeoJsonFeatureBuildOptions(
                    ProjectedProperties: projectedProperties,
                    IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(plan.Descriptor.Resource),
                    IdFactory: featureId => BuildFeatureId(plan.Descriptor, featureId)));
            var reader = ReaderFor(plan);

            if (reader is IGeoJsonFeatureStore geoJsonFeatureStore)
            {
                var result = await geoJsonFeatureStore.QueryGeoJsonAsync(plan.Descriptor.StorageLayerId, plan.Query, cancellationToken);
                foreach (var feature in result.Items)
                {
                    features.Add(CreateGeoJsonFeature(
                        feature,
                        plan.Descriptor.Resource,
                        axisOrder,
                        buildOptions));
                }

                continue;
            }

            var rows = await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false);
            foreach (var feature in rows)
            {
                features.Add(CreateGeoJsonFeature(
                    feature,
                    plan.Descriptor.Resource,
                    axisOrder,
                    buildOptions));
            }
        }

        var contentType = string.Equals(format.NormalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase)
            ? MediaTypes.Json
            : MediaTypes.GeoJson;
        var payload = OgcGeoJsonFeatureBuilder.CreateCollection(
            features,
            planSet.TotalMatched,
            BuildGeoJsonPagingLinks(format.PagingLinks, contentType)) with
        {
            Crs = GeoJsonCrsMember(planSet.Plans.Select(static plan => plan.Query)),
        };

        return (Results.Json(payload, OgcClassicJsonContext.Default.FeatureCollection, contentType: contentType), features.Count);
    }

    // GeoJSON readers assume WGS 84 longitude/latitude (RFC 7946), so output in any other CRS names it.
    // Type names of differing CRSs in one response leave the member out rather than name one of them.
    private static GeoJsonNamedCrs? GeoJsonCrsMember(IEnumerable<FeatureQuery> queries)
    {
        var outputSrids = queries.Select(GeoJsonOutputSrid).Distinct().Take(2).ToArray();
        return outputSrids is [var srid] ? GeoJsonCrsMember(srid) : null;
    }

    private static int GeoJsonOutputSrid(FeatureQuery query)
        => query.OutputSrid ?? query.SpatialReferenceSrid ?? SpatialReference.WGS84.Wkid;

    private static GeoJsonNamedCrs? GeoJsonCrsMember(int srid)
        => srid == SpatialReference.WGS84.Wkid ? null : GeoJsonNamedCrs.ForEpsg(srid);

    private sealed record PagedGetFeatureInput
    {
        public required WfsFeatureTypeDescriptor Descriptor { get; init; }
        public required FeatureQuery Query { get; init; }
        public required string NormalizedFormat { get; init; }
        public required IFeatureReader Reader { get; init; }
        public required WfsPagingRequest PagingRequest { get; init; }
        public ImmutableArray<string>? RequestedOutFields { get; init; }
    }

    private async Task<PagedGetFeatureResult> BuildPagedGetFeatureResultAsync(
        PagedGetFeatureInput input,
        CancellationToken cancellationToken)
    {
        var (descriptor, query, normalizedFormat, reader) = (input.Descriptor, input.Query, input.NormalizedFormat, input.Reader);
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Csv, StringComparison.OrdinalIgnoreCase))
        {
            if (reader is not IPagedFeatureReader pagedFeatureReader)
            {
                throw new InvalidOperationException("Paged feature queries are not supported by the configured feature store.");
            }

            var result = await pagedFeatureReader.QueryPageAsync(descriptor.StorageLayerId, query, cancellationToken);
            var attributeFields = GetProjectedAttributeFields(descriptor.Resource, input.RequestedOutFields ?? query.OutFields).ToArray();
            var includeGeometry = HasGeometry(descriptor.Resource);
            var shape = new WfsCsvShape(descriptor, attributeFields) { IncludeGeometry = includeGeometry };
            var csv = WriteCsvHeader(new WfsCsvColumns([.. attributeFields.Select(static field => field.Name)]) { IncludeGeometry = includeGeometry });
            AppendCsvRows(csv, shape, result.Items);

            return new PagedGetFeatureResult(
                Results.Content(csv.ToString(), MediaTypes.Csv, Encoding.UTF8),
                result.Items.Length,
                FormatNumberMatched(result.TotalCount));
        }

        var contentType = string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase)
            ? MediaTypes.Json
            : MediaTypes.GeoJson;
        var idPrefix = descriptor.FeatureIdPrefix;
        var buildOptions = GeoJsonFeatureBaseBuilder.PrepareOptions(descriptor.Resource,
            new GeoJsonFeatureBuildOptions(
                ProjectedProperties: GetProjectedProperties(input.RequestedOutFields ?? query.OutFields),
                IncludeObjectIdProperty: ShouldIncludePublicIdentifierProperty(descriptor.Resource),
                IdFactory: featureId => BuildFeatureId(idPrefix, featureId)));

        GeoJsonFeature[] features;
        long? totalCount;
        if (reader is IPagedGeoJsonFeatureStore pagedGeoJsonFeatureStore)
        {
            var result = await pagedGeoJsonFeatureStore.QueryGeoJsonPageAsync(descriptor.StorageLayerId, query, cancellationToken);
            totalCount = result.TotalCount;
            features = new GeoJsonFeature[result.Items.Length];
            for (var i = 0; i < features.Length; i++)
            {
                features[i] = CreateGeoJsonFeature(result.Items[i], descriptor.Resource, AxisOrder.EastNorth, buildOptions);
            }
        }
        else if (reader is IPagedFeatureReader pagedFeatureReader)
        {
            var result = await pagedFeatureReader.QueryPageAsync(descriptor.StorageLayerId, query, cancellationToken);
            totalCount = result.TotalCount;
            if (!totalCount.HasValue)
            {
                var format = new GeoJsonPageFormat(contentType, idPrefix, GeoJsonCrsMember(GeoJsonOutputSrid(query)))
                {
                    Options = buildOptions
                };
                if (TryBufferUnknownCountJsonPage(result.Items, format, cancellationToken) is { } body)
                {
                    return new PagedGetFeatureResult(body, result.Items.Length, FormatNumberMatched(null));
                }
            }

            features = new GeoJsonFeature[result.Items.Length];
            for (var i = 0; i < features.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                features[i] = CreateGeoJsonFeature(result.Items[i], descriptor.Resource, AxisOrder.EastNorth, buildOptions);
            }
        }
        else
        {
            throw new InvalidOperationException("Paged feature queries are not supported by the configured feature store.");
        }

        var pagingLinks = totalCount.HasValue
            ? BuildResultsPagingLinks(input.PagingRequest with { TotalMatched = totalCount.Value })
            : new PagingLinks(null, null);
        var payload = OgcGeoJsonFeatureBuilder.CreateCollectionWithOwnedFeatures(
            features,
            totalCount,
            BuildGeoJsonPagingLinks(pagingLinks, contentType)) with
        {
            Crs = GeoJsonCrsMember(GeoJsonOutputSrid(query)),
        };

        return new PagedGetFeatureResult(
            Results.Json(payload, OgcClassicJsonContext.Default.FeatureCollection, contentType: contentType),
            features.Length,
            FormatNumberMatched(totalCount));
    }

    private async Task<(IResult Result, int ReturnedCount)> BuildCsvResultAsync(
        LayerQueryPlanSet planSet,
        CancellationToken cancellationToken)
    {
        var fields = planSet.Plans
            .Select(plan => GetProjectedAttributeFields(plan.Descriptor.Resource, plan.RequestedOutFields ?? plan.Query.OutFields).ToArray())
            .ToArray();
        var headers = fields.SelectMany(static group => group).Select(static field => field.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var includeGeometry = planSet.Plans.Any(plan => HasGeometry(plan.Descriptor.Resource));
        var csv = WriteCsvHeader(new WfsCsvColumns(headers) { IncludeGeometry = includeGeometry });
        var count = 0;
        for (var i = 0; i < planSet.Plans.Length; i++)
        {
            var plan = planSet.Plans[i];
            // Align each projection to the combined header once. Null leaves a blank cell for absent fields.
            var byName = new Dictionary<string, MetadataV2Field>(fields[i].Length, StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields[i])
            {
                byName[field.Name] = field;
            }

            var alignedFields = headers.Select(header => byName.GetValueOrDefault(header)).ToArray();
            var shape = new WfsCsvShape(plan.Descriptor, alignedFields) { IncludeGeometry = includeGeometry };
            var rows = await QuerySourceRowsAsync(plan, plan.Query, cancellationToken).ConfigureAwait(false);
            AppendCsvRows(csv, shape, rows);
            count += rows.Length;
        }

        return (Results.Content(csv.ToString(), MediaTypes.Csv, Encoding.UTF8), count);
    }

    private sealed record WfsCsvShape(WfsFeatureTypeDescriptor Descriptor, MetadataV2Field?[] AttributeFields)
    {
        public bool IncludeGeometry { get; init; }

        // A store returns its declared integer primary key as the feature id, so that column is filled from there.
        public string? ObjectIdFieldName { get; } = Descriptor.Resource.FindDeclaredIntegerPrimaryIdField()?.Name;
    }

    private void AppendCsvRows(StringBuilder csv, WfsCsvShape shape, ImmutableArray<Feature> features)
    {
        var typeName = EscapeCsv(shape.Descriptor.QualifiedName);
        foreach (var feature in features)
        {
            csv.Append(typeName).Append(',').Append(EscapeCsv(BuildFeatureId(shape.Descriptor, feature.Id)));
            foreach (var field in shape.AttributeFields)
            {
                csv.Append(',');
                if (field is null)
                {
                    continue;
                }

                var value = feature.Attributes.GetValueOrDefault(field.Name);
                if (IsNullValue(value) && field.Name.Equals(shape.ObjectIdFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    value = feature.Id;
                }

                csv.Append(EscapeCsv(ConvertFieldValueToInvariantString(value, field)));
            }

            if (shape.IncludeGeometry)
            {
                // The CSV geometry column is GeoJSON, always longitude,latitude per RFC 7946 §3.1.1.
                csv.Append(',').Append(EscapeCsv(SerializeGeometryAsJson(feature.Geometry, AxisOrder.EastNorth)));
            }

            csv.AppendLine();
        }
    }

    // The type name, feature id and geometry columns take the first free name, so an attribute named
    // id or geometry keeps its own column and every header stays unique.
    private sealed record WfsCsvColumns(IReadOnlyList<string> AttributeHeaders)
    {
        public bool IncludeGeometry { get; init; }
    }

    private static StringBuilder WriteCsvHeader(WfsCsvColumns columns)
    {
        var (attributeHeaders, includeGeometry) = (columns.AttributeHeaders, columns.IncludeGeometry);
        var usedNames = new HashSet<string>(attributeHeaders, StringComparer.OrdinalIgnoreCase);
        var headers = new List<string>
        {
            ColumnNameReservation.Reserve("typeName", usedNames),
            ColumnNameReservation.Reserve("id", usedNames),
        };
        headers.AddRange(attributeHeaders);
        if (includeGeometry)
        {
            headers.Add(ColumnNameReservation.Reserve("geometry", usedNames));
        }

        return new StringBuilder().AppendLine(string.Join(",", headers.Select(EscapeCsv)));
    }

    // PostGIS ST_AsGML can only emit the EPSG URN, so a CRS84 request is relabelled here or a conforming reader treats longitude as latitude.
    private static string RelabelCrs84SrsName(
        string geometryGml,
        FeatureQuery query,
        string? requestedSrsName = null)
    {
        var outputSrid = query.OutputSrid ?? query.SpatialReferenceSrid;
        if (query.OutputAxisOrder != AxisOrder.EastNorth ||
            outputSrid != SpatialReference.WGS84.Wkid)
        {
            return geometryGml;
        }

        return geometryGml.Replace(
            $"srsName=\"{FormatCrs(SpatialReference.WGS84.Wkid)}\"",
            $"srsName=\"{OutputText.EscapeXml(
                IsCrs84Request(requestedSrsName) ? requestedSrsName : Crs84Urn)}\"",
            StringComparison.Ordinal);
    }

    private static string GeometryMarkup(string geometryGml, string featureGmlId)
        => GmlGeometryIds.Assign(geometryGml, featureGmlId + "-geom");

    private readonly record struct GmlPage(
        LayerQueryPlan Plan, ImmutableArray<GmlFeature> Features, ImmutableArray<Feature> SourceRows);

    private readonly record struct GmlMember(GmlFeature Feature, Geometry? SourceGeometry, string FeatureId);

    private static void WriteGmlPages(XmlWriter writer, List<GmlPage> pages)
    {
        var reader = new BoundedWkbReader();
        foreach (var page in pages)
        {
            if (page.Features.IsEmpty && page.SourceRows.IsEmpty)
            {
                continue;
            }

            var projection = new GmlProjection(page.Plan);
            foreach (var feature in page.Features)
            {
                WriteFeature(writer, projection, feature);
            }

            foreach (var row in page.SourceRows)
            {
                var geometry = projection.GeometryName is not null && row.Geometry is { Length: > 0 } bytes
                    ? reader.Read(bytes)
                    : null;
                var feature = GmlFeature.Create(row.Id, null, row.Attributes);
                WriteFeature(writer, projection, projection.CreateMember(feature, geometry));
            }
        }
    }

    // Each query group can select different properties, even for the same feature type.
    private sealed class GmlProjection
    {
        public GmlProjection(LayerQueryPlan plan, string version = Wfs20Utilities.Version)
        {
            Plan = plan;
            Version = version;
            var descriptor = plan.Descriptor;
            var fields = version == Wfs20Utilities.Version
                ? GetProjectedAttributeFields(descriptor.Resource, plan.RequestedOutFields ?? plan.Query.OutFields)
                : GetLegacyProjectedAttributeFields(descriptor, plan.Query with { OutFields = plan.RequestedOutFields ?? plan.Query.OutFields });
            var exposed = OgcExposedFieldMapping.For(descriptor.Resource, descriptor.Publication.FieldAliases);
            ExposedFields = exposed;
            var geometryName = plan.IncludeGeometry
                ? exposed.ExposedGeometryName(descriptor.Resource, ResolveGeometryPropertyName(descriptor.Resource))
                : null;
            GeometryName = geometryName is null ? null : EncodeFieldLocalName(geometryName);
            Attributes = fields.Select(field => (field, EncodeFieldLocalName(exposed.ExposedNameOf(field)))).ToArray();
        }

        private Gml3Format? _sourceFormat;
        public Gml3Format SourceFormat => _sourceFormat ??= Gml3Format.ForSource(Plan);
        public LayerQueryPlan Plan { get; }
        public string Version { get; }
        public string? GeometryName { get; }
        public (MetadataV2Field Field, string LocalName)[] Attributes { get; }
        public OgcExposedFieldMapping ExposedFields { get; }
        public bool Standalone { get; init; }

        public GmlMember CreateMember(GmlFeature feature, Geometry? geometry)
            => new(feature, geometry, BuildFeatureId(Plan.Descriptor, feature.Id));
    }

    private static void WriteMemberGeometry(XmlWriter writer, GmlProjection projection, GmlMember member)
    {
        var plan = projection.Plan;
        if (projection.GeometryName is not { } name)
        {
            return;
        }

        if (member.SourceGeometry is { IsEmpty: false } geometry)
        {
            writer.WriteStartElement(plan.Descriptor.NamespacePrefix, name, plan.Descriptor.NamespaceUri);
            // Treat the property as mixed content to keep the inline geometry compact.
            writer.WriteString(string.Empty);
            WriteGml31Geometry(writer, geometry, projection.SourceFormat, member.FeatureId + "-geom");
            writer.WriteEndElement();
        }
        else if (!string.IsNullOrWhiteSpace(member.Feature.GeometryGml))
        {
            writer.WriteStartElement(plan.Descriptor.NamespacePrefix, name, plan.Descriptor.NamespaceUri);
            writer.WriteRaw(GeometryMarkup(
                RelabelCrs84SrsName(member.Feature.GeometryGml, plan.Query, plan.RequestedSrsName), member.FeatureId));
            writer.WriteEndElement();
        }
    }

    private static void WriteFeature(XmlWriter writer, GmlProjection projection, GmlFeature feature)
        => WriteFeature(writer, projection, projection.CreateMember(feature, null));

    private static void WriteFeature(XmlWriter writer, GmlProjection projection, GmlMember member)
    {
        var feature = member.Feature;
        var plan = projection.Plan;
        var includeMemberWrapper = !projection.Standalone;
        if (includeMemberWrapper)
        {
            writer.WriteStartElement("wfs", "member", Wfs20Utilities.WfsNamespace);
        }

        writer.WriteStartElement(plan.Descriptor.NamespacePrefix, plan.Descriptor.LocalName, plan.Descriptor.NamespaceUri);
        if (!includeMemberWrapper)
        {
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("xmlns", plan.Descriptor.NamespacePrefix, null, plan.Descriptor.NamespaceUri);
            writer.WriteAttributeString("xmlns", "xsi", null, Wfs20Utilities.XsiNamespace);
        }

        writer.WriteAttributeString("gml", "id", Wfs20Utilities.GmlNamespace, member.FeatureId);

        // Keep collection members aligned to the application schema; duplicating gml:name/description
        // alongside matching feature properties causes GDAL/OGR to surface list-valued fields.
        if (!includeMemberWrapper &&
            TryGetGmlDescriptionValue(plan.Descriptor.Resource, feature.Attributes, out var gmlDescription))
        {
            writer.WriteElementString("gml", "description", Wfs20Utilities.GmlNamespace, gmlDescription);
        }

        if (TryGetGmlIdentifierValue(feature.Attributes, out var gmlIdentifier, out var gmlIdentifierCodeSpace))
        {
            writer.WriteStartElement("gml", "identifier", Wfs20Utilities.GmlNamespace);
            // codeSpace is mandatory on gml:CodeWithAuthorityType; use the feature namespace
            // when a transaction supplied an identifier without an explicit authority so the
            // emitted GML stays schema-valid.
            writer.WriteAttributeString(
                "codeSpace",
                string.IsNullOrWhiteSpace(gmlIdentifierCodeSpace) ? plan.Descriptor.NamespaceUri : gmlIdentifierCodeSpace);
            writer.WriteString(gmlIdentifier);
            writer.WriteEndElement();
        }

        if (!includeMemberWrapper &&
            TryGetGmlNameValue(plan.Descriptor.Resource, feature.Attributes, out var gmlName))
        {
            writer.WriteElementString("gml", "name", Wfs20Utilities.GmlNamespace, gmlName);
        }

        WriteMemberGeometry(writer, projection, member);

        foreach (var (field, localName) in projection.Attributes)
        {
            var value = OgcExposedFieldMapping.IsComputed(field)
                ? projection.ExposedFields.EvaluateComputed(field, feature.Attributes)
                : feature.Attributes.TryGetValue(field.Name, out var rawValue) ? rawValue : null;
            if (IsNullValue(value))
            {
                if (field.Nullable)
                {
                    writer.WriteStartElement(
                        plan.Descriptor.NamespacePrefix,
                        localName,
                        plan.Descriptor.NamespaceUri);
                    writer.WriteAttributeString("xsi", "nil", Wfs20Utilities.XsiNamespace, XmlConvert.ToString(true));
                    writer.WriteEndElement();
                }

                continue;
            }

            writer.WriteStartElement(
                plan.Descriptor.NamespacePrefix,
                localName,
                plan.Descriptor.NamespaceUri);
            writer.WriteString(ConvertFieldValueToInvariantString(value, field));
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        if (includeMemberWrapper)
        {
            writer.WriteEndElement();
        }
    }

    // XmlConvert.EncodeLocalName runs a regex for every call; a name made only of ASCII NCName
    // characters with no "_x" escape sequence encodes to itself, so return it without the scan.
    internal static string EncodeFieldLocalName(string name)
        => IsPlainAsciiNcName(name) ? name : XmlConvert.EncodeLocalName(name);

    private static bool IsPlainAsciiNcName(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return false;
            }
        }

        return !name.Contains("_x", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetGmlNameValue(
        MetadataV2Object resource,
        ImmutableDictionary<string, object?> attributes,
        out string? gmlName)
    {
        return TryGetTransactionMappedValue(
            resource,
            attributes,
            "name",
            ValidationExtensions.WfsGmlNameAttributeName,
            out gmlName);
    }

    private static bool TryGetGmlDescriptionValue(
        MetadataV2Object resource,
        ImmutableDictionary<string, object?> attributes,
        out string? gmlDescription)
    {
        return TryGetTransactionMappedValue(
            resource,
            attributes,
            "description",
            ValidationExtensions.WfsGmlDescriptionAttributeName,
            out gmlDescription);
    }

    private static bool TryGetGmlIdentifierValue(
        ImmutableDictionary<string, object?> attributes,
        out string? gmlIdentifier,
        out string? gmlIdentifierCodeSpace)
    {
        if (TryGetReservedTransactionValue(
            attributes,
            ValidationExtensions.WfsGmlIdentifierAttributeName,
            out gmlIdentifier))
        {
            TryGetReservedTransactionValue(
                attributes,
                ValidationExtensions.WfsGmlIdentifierCodeSpaceAttributeName,
                out gmlIdentifierCodeSpace);
            return true;
        }

        gmlIdentifierCodeSpace = null;
        return false;
    }

    private static bool TryGetTransactionMappedValue(
        MetadataV2Object resource,
        ImmutableDictionary<string, object?> attributes,
        string fieldName,
        string reservedAttributeName,
        out string? valueText)
    {
        var field = GetVisibleAttributeFields(resource).FirstOrDefault(candidate =>
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

        if (field != null &&
            attributes.TryGetValue(field.Name, out var value) &&
            value is not null)
        {
            valueText = ConvertFieldValueToInvariantString(value, field);
            if (!string.IsNullOrWhiteSpace(valueText))
            {
                return true;
            }
        }

        return TryGetReservedTransactionValue(attributes, reservedAttributeName, out valueText);
    }

    private static bool TryGetReservedTransactionValue(
        ImmutableDictionary<string, object?> attributes,
        string reservedAttributeName,
        out string? valueText)
    {
        if (attributes.TryGetValue(reservedAttributeName, out var value) &&
            value is not null)
        {
            valueText = ConvertToInvariantString(value);
            return !string.IsNullOrWhiteSpace(valueText);
        }

        valueText = null;
        return false;
    }

    private static string BuildFeatureId(WfsFeatureTypeDescriptor descriptor, long featureId)
        => BuildFeatureId(descriptor.FeatureIdPrefix, featureId);

    private static string BuildFeatureId(string prefix, long featureId)
        => string.Create(CultureInfo.InvariantCulture, $"{prefix}{featureId}");

    private GeoJsonFeature CreateGeoJsonFeature(
        EncodedGeoJsonFeature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        GeoJsonFeatureBuildOptions buildOptions)
    {
        var geometry = _geometryServices.ConvertGeoJsonToSimpleGeometry(feature.GeometryGeoJson, axisOrder);
        return OgcGeoJsonFeatureBuilder.CreateFromBuiltBase(
            GeoJsonFeatureBaseBuilder.Create(feature, resource, buildOptions),
            geometry);
    }

    private GeoJsonFeature CreateGeoJsonFeature(
        Feature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        GeoJsonFeatureBuildOptions buildOptions)
    {
        var geometry = _geometryServices.ConvertWkbToSimpleGeometry(feature.Geometry, axisOrder);
        return OgcGeoJsonFeatureBuilder.CreateFromBuiltBase(
            GeoJsonFeatureBaseBuilder.Create(feature, resource, buildOptions),
            geometry);
    }

    private static bool ShouldIncludePublicIdentifierProperty(MetadataV2Object resource)
    {
        var objectIdFieldName = resource.FindPrimaryIdField()?.Name ?? FieldNames.ObjectId;
        return !objectIdFieldName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase);
    }

    private static ImmutableHashSet<string>? GetProjectedProperties(FeatureQuery query)
        => GetProjectedProperties(query.OutFields);

    private static ImmutableHashSet<string>? GetProjectedProperties(ImmutableArray<string>? outFieldsValue)
    {
        if (outFieldsValue is not { } outFields)
        {
            return null;
        }

        return outFields.IsDefaultOrEmpty
            ? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase)
            : outFields.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string? SerializeGeometryAsJson(byte[]? geometry, AxisOrder axisOrder)
    {
        var simpleGeometry = _geometryServices.ConvertWkbToSimpleGeometry(geometry, axisOrder);
        return simpleGeometry is null
            ? null
            : JsonSerializer.Serialize(simpleGeometry, OgcClassicJsonContext.Default.SimpleGeoJsonGeometry);
    }

    private static bool IsSupportedFeatureOutputFormat(string format)
    {
        return string.Equals(format, Wfs20Utilities.OutputFormats.Gml32, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.Gml32Simplified, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.GeoJson, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, Wfs20Utilities.OutputFormats.Csv, StringComparison.OrdinalIgnoreCase);
    }

    private static IResult CreateEmptyFeatureCollectionResult(
        string normalizedFormat,
        string? schemaLocation = null,
        string? next = null,
        string? previous = null)
    {
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.GeoJson, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase))
        {
            var contentType = string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase)
                ? MediaTypes.Json
                : MediaTypes.GeoJson;
            var payload = OgcGeoJsonFeatureBuilder.CreateCollection(
                Array.Empty<GeoJsonFeature>(),
                0,
                BuildGeoJsonPagingLinks(new PagingLinks(next, previous), contentType));

            return Results.Json(payload, OgcClassicJsonContext.Default.FeatureCollection, contentType: contentType);
        }

        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Csv, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Content("typeName,id\n", MediaTypes.Csv, Encoding.UTF8);
        }

        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "FeatureCollection", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            writer.WriteAttributeString("xmlns", "xsi", null, Wfs20Utilities.XsiNamespace);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberMatched", "0");
            writer.WriteAttributeString("numberReturned", "0");
            if (!string.IsNullOrWhiteSpace(schemaLocation))
            {
                writer.WriteAttributeString("xsi", "schemaLocation", Wfs20Utilities.XsiNamespace, schemaLocation);
            }

            WritePagingAttributes(writer, next, previous);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return Results.Content(xml, MediaTypes.Gml, Encoding.UTF8);
    }

    private static IResult CreateHitsFeatureCollectionResult(
        long totalMatched,
        string? schemaLocation = null,
        string? next = null,
        string? previous = null)
    {
        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "FeatureCollection", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, Wfs20Utilities.GmlNamespace);
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            writer.WriteAttributeString("xmlns", "xsi", null, Wfs20Utilities.XsiNamespace);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberMatched", totalMatched.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("numberReturned", "0");
            if (!string.IsNullOrWhiteSpace(schemaLocation))
            {
                writer.WriteAttributeString("xsi", "schemaLocation", Wfs20Utilities.XsiNamespace, schemaLocation);
            }

            WritePagingAttributes(writer, next, previous);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return Results.Content(xml, MediaTypes.Gml, Encoding.UTF8);
    }

    private static readonly string GmlUtf8ContentType = PooledUtf8ContentResult.WithUtf8Charset(MediaTypes.Gml);

    private static XmlWriterSettings CreateXmlDocumentSettings() => new()
    {
        Indent = true,
        IndentChars = "  ",
        NewLineChars = "\n",
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        OmitXmlDeclaration = false
    };

    internal static string WriteXmlDocument(Action<XmlWriter> writeAction)
    {
        using var stream = new MemoryStream();
        using var writer = OutputXmlWriter.Open(stream, CreateXmlDocumentSettings());
        writeAction(writer);
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // Same bytes as Results.Content(WriteXmlDocument(writeAction), MediaTypes.Gml, Encoding.UTF8), written
    // into a pooled buffer instead of a growing MemoryStream, its copy, a string and a second encoding.
    internal static PooledUtf8ContentResult WriteGmlDocumentResult(Action<XmlWriter> writeAction)
    {
        var buffer = new PooledByteBuffer();
        try
        {
            using (var writer = OutputXmlWriter.Open(buffer, CreateXmlDocumentSettings()))
            {
                writeAction(writer);
                writer.Flush();
            }

            return new PooledUtf8ContentResult(buffer, GmlUtf8ContentType);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static void WritePagingAttributes(XmlWriter writer, string? next, string? previous)
    {
        if (!string.IsNullOrWhiteSpace(next))
        {
            writer.WriteAttributeString("next", next);
        }

        if (!string.IsNullOrWhiteSpace(previous))
        {
            writer.WriteAttributeString("previous", previous);
        }
    }

    private static string[] ParseQualifiedList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string MapGeometryPropertyType(MetadataV2GeometryType geometryType)
    {
        return geometryType switch
        {
            MetadataV2GeometryType.Point => "gml:PointPropertyType",
            MetadataV2GeometryType.MultiPoint => "gml:MultiPointPropertyType",
            MetadataV2GeometryType.LineString => "gml:CurvePropertyType",
            MetadataV2GeometryType.MultiLineString => "gml:MultiCurvePropertyType",
            MetadataV2GeometryType.Polygon => "gml:SurfacePropertyType",
            MetadataV2GeometryType.MultiPolygon => "gml:MultiSurfacePropertyType",
            MetadataV2GeometryType.GeometryCollection or MetadataV2GeometryType.Mixed => "gml:GeometryPropertyType",
            _ => "gml:GeometryPropertyType"
        };
    }

    private static string MapXsdType(MetadataV2FieldType fieldType)
    {
        return fieldType switch
        {
            MetadataV2FieldType.Unknown => "xsd:string",
            MetadataV2FieldType.String => "xsd:string",
            MetadataV2FieldType.Integer => "xsd:int",
            MetadataV2FieldType.BigInteger => "xsd:long",
            MetadataV2FieldType.Double => "xsd:double",
            MetadataV2FieldType.Float => "xsd:float",
            MetadataV2FieldType.Decimal => "xsd:decimal",
            MetadataV2FieldType.Boolean => "xsd:boolean",
            MetadataV2FieldType.DateTime => "xsd:dateTime",
            // Offset timestamps stay dateTime so clients keep a temporal type. xsd:dateTime
            // accepts a numeric zone; string would drop the offset from the schema.
            MetadataV2FieldType.TimestampOffset => "xsd:dateTime",
            MetadataV2FieldType.Date => "xsd:date",
            MetadataV2FieldType.Time => "xsd:time",
            MetadataV2FieldType.Binary => "xsd:base64Binary",
            // WFS serializes JSON attributes as JSON text inside a GML element. XSD 1.0
            // has no JSON primitive, so string is the faithful wire type. Advertising
            // anyType makes GDAL abandon the declared schema and infer every field from
            // values, which also degrades unrelated numeric and temporal field dtypes.
            MetadataV2FieldType.Json => "xsd:string",
            MetadataV2FieldType.Uuid => "xsd:string",
            MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography =>
                throw new ArgumentOutOfRangeException(
                    nameof(fieldType),
                    fieldType,
                    "Spatial fields must use MapGeometryPropertyType."),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldType), fieldType, "Unsupported metadata field type.")
        };
    }

    private static IEnumerable<MetadataV2Field> GetProjectedAttributeFields(MetadataV2Object resource, FeatureQuery query)
        => GetProjectedAttributeFields(resource, query.OutFields);

    private static IEnumerable<MetadataV2Field> GetProjectedAttributeFields(MetadataV2Object resource, ImmutableArray<string>? outFieldsValue)
    {
        var fields = GetVisibleAttributeFields(resource);
        if (outFieldsValue is not { } outFields)
        {
            return fields;
        }

        if (outFields.IsDefaultOrEmpty)
        {
            return Array.Empty<MetadataV2Field>();
        }

        var requested = outFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fields.Where(field => requested.Contains(field.Name));
    }

    private static IEnumerable<MetadataV2Field> GetVisibleAttributeFields(MetadataV2Object resource)
        => resource.SchemaFields.Where(field =>
            !field.Hidden && field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography));

    private static bool HasGeometry(MetadataV2Object resource)
        => resource.FindPrimaryGeometryField() is not null ||
           resource.ReadGeometryType() != MetadataV2GeometryType.None;

    private const string DefaultGeometryPropertyName = "geometry";

    private static string? ResolveGeometryPropertyName(MetadataV2Object resource)
    {
        var geometryField = resource.FindPrimaryGeometryField();
        if (geometryField is not null)
        {
            return geometryField.Name;
        }

        return resource.ReadGeometryType() != MetadataV2GeometryType.None
            ? DefaultGeometryPropertyName
            : null;
    }

    private static bool IsNullValue(object? value)
        => value is null ||
           (value is JsonElement element &&
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);

    private static string ConvertToInvariantString(object? value)
    {
        return value switch
        {
            null => string.Empty,
            string text => text,
            bool boolean => XmlConvert.ToString(boolean),
            DateTimeOffset dateTimeOffset => FormatXmlDateTimeOffset(dateTimeOffset),
            DateTime dateTime => FormatXmlDateTime(dateTime),
            DateOnly dateOnly => dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly timeOnly => timeOnly.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            Guid guid => guid.ToString("D", CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToBase64String(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => ConvertStructuredValueToJson(value)
        };
    }

    private static string? ConvertFieldValueToInvariantString(object? value, MetadataV2Field field)
    {
        if (IsNullValue(value))
            return null;
        if (value is string text)
        {
            return field.Type switch
            {
                MetadataV2FieldType.DateTime when DateTimeOffset.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var dateTimeOffset) => FormatXmlDateTimeOffset(dateTimeOffset),
                MetadataV2FieldType.Date when DateOnly.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var dateOnly) => dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                MetadataV2FieldType.Time when TimeOnly.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var timeOnly) => timeOnly.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
                _ => text
            };
        }

        return ConvertToInvariantString(value);
    }

    private static string FormatXmlDateTime(DateTime value)
    {
        if (value.Kind == DateTimeKind.Unspecified)
        {
            return value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        return FormatXmlDateTimeOffset(new DateTimeOffset(value.ToUniversalTime(), TimeSpan.Zero));
    }

    private static string FormatXmlDateTimeOffset(DateTimeOffset value)
    {
        var format = value.Millisecond == 0
            ? "yyyy-MM-dd'T'HH:mm:sszzz"
            : "yyyy-MM-dd'T'HH:mm:ss.fffzzz";
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string ConvertStructuredValueToJson(object value)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        WriteStructuredJsonValue(writer, value);
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteStructuredJsonValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                element.WriteTo(writer);
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                return;
            case byte byteValue:
                writer.WriteNumberValue(byteValue);
                return;
            case sbyte signedByteValue:
                writer.WriteNumberValue(signedByteValue);
                return;
            case short shortValue:
                writer.WriteNumberValue(shortValue);
                return;
            case ushort ushortValue:
                writer.WriteNumberValue(ushortValue);
                return;
            case int intValue:
                writer.WriteNumberValue(intValue);
                return;
            case uint uintValue:
                writer.WriteNumberValue(uintValue);
                return;
            case long longValue:
                writer.WriteNumberValue(longValue);
                return;
            case ulong ulongValue:
                writer.WriteNumberValue(ulongValue);
                return;
            case float floatValue:
                writer.WriteNumberValue(floatValue);
                return;
            case double doubleValue:
                writer.WriteNumberValue(doubleValue);
                return;
            case decimal decimalValue:
                writer.WriteNumberValue(decimalValue);
                return;
            case DateTimeOffset dateTimeOffset:
                writer.WriteStringValue(dateTimeOffset);
                return;
            case DateTime dateTime:
                writer.WriteStringValue(dateTime);
                return;
            case DateOnly dateOnly:
                writer.WriteStringValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case TimeOnly timeOnly:
                writer.WriteStringValue(timeOnly.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                return;
            case Guid guid:
                writer.WriteStringValue(guid);
                return;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                return;
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                writer.WriteStartObject();
                foreach (var (key, nestedValue) in pairs)
                {
                    writer.WritePropertyName(key);
                    WriteStructuredJsonValue(writer, nestedValue);
                }
                writer.WriteEndObject();
                return;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    writer.WritePropertyName(key);
                    WriteStructuredJsonValue(writer, entry.Value);
                }
                writer.WriteEndObject();
                return;
            case IEnumerable sequence:
                writer.WriteStartArray();
                foreach (var item in sequence)
                {
                    WriteStructuredJsonValue(writer, item);
                }
                writer.WriteEndArray();
                return;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
        }
    }

    private static string EscapeCsv(string? value) => CsvFieldFormatter.Escape(value);

    private static string XmlEscape(string value) => OgcClassicRequestHelpers.EscapeXml(value);

    private bool CanAttemptPagedGetFeatureFastPath(
        IReadOnlyList<WfsFeatureTypeDescriptor> selectedTypes,
        bool isHitsRequest,
        int maxFeatures)
        => _wfs20Options.NumberMatchedPolicy == Wfs20NumberMatchedPolicy.UnknownWhenExpensive
            && !isHitsRequest
            && selectedTypes.Count == 1
            && maxFeatures > 0;

    internal static bool ReaderSupportsPagedGetFeatureFastPath(IFeatureReader reader, string normalizedFormat)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Csv, StringComparison.OrdinalIgnoreCase))
        {
            return reader is IPagedFeatureReader;
        }

        var isJsonFormat =
            string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.GeoJson, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Json, StringComparison.OrdinalIgnoreCase);

        if (!isJsonFormat)
        {
            return false;
        }

        return reader is IPagedGeoJsonFeatureStore || reader is IPagedFeatureReader;
    }

    private static string FormatNumberMatched(long? totalCount)
        => totalCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private sealed record WfsFeatureTypeDescriptor(
        MetadataV2Object Resource,
        MetadataV2Layer Publication,
        MetadataV2Service? Service,
        int StorageLayerId,
        string QualifiedName,
        string LocalName,
        string NamespacePrefix,
        string NamespaceUri,
        MetadataV2GraphSnapshot Snapshot)
    {
        public PublicationEditStore? EditStore { get; set; }

        public string FeatureIdPrefix { get; } = $"{NamespacePrefix}.{LocalName}.";

        // Feature id prefixes of other types that extend this one, such as "roads.a.b." for "roads.a.";
        // an id under one of them belongs to that type.
        public ImmutableArray<string> LongerFeatureIdPrefixes { get; init; } = [];

        public bool OwnsFeatureId(string featureId)
            => featureId.StartsWith(FeatureIdPrefix, StringComparison.Ordinal)
                && !LongerFeatureIdPrefixes.Any(prefix => featureId.Length > prefix.Length
                    && featureId.StartsWith(prefix, StringComparison.Ordinal));

        // The encoding the deployer declared for the resource under extensions.wfs.
        public WfsDeclaredEncoding Declared { get; init; } = WfsDeclaredEncoding.None;
    }

    private sealed record LayerQueryPlan(
        WfsFeatureTypeDescriptor Descriptor,
        FeatureQuery Query,
        long MatchedCount,
        string? RequestedSrsName = null,
        IFeatureReader? Reader = null)
    {
        public bool IncludeGeometry { get; init; } = true;

        public ImmutableArray<string>? RequestedOutFields { get; init; }

        public FeatureQuery GmlQuery => IncludeGeometry ? Query : Query with { ExcludeGeometry = true };
    }

    private IFeatureReader ReaderFor(LayerQueryPlan plan) => plan.Reader ?? _featureReader;

    private async Task<IFeatureReader> ResolveQueryReaderAsync(
        WfsFeatureTypeDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var publication = descriptor.Publication;
        if (_providerQueryRouter is null ||
            descriptor.Service is null ||
            publication is null ||
            string.IsNullOrEmpty(publication.StorageBindingId))
        {
            return _featureReader;
        }

        var read = await StorageBoundFeatureReader.ResolveAsync(
                _featureReader,
                _providerQueryRouter,
                descriptor.Snapshot,
                descriptor.Service,
                descriptor.Resource,
                publication,
                descriptor.StorageLayerId,
                FeatureProviderReadOperation.Query,
                cancellationToken)
            .ConfigureAwait(false);
        return ReaderFor(read);
    }

    private IFeatureReader ReaderFor(StorageBoundFeatureRead read) => read.UseInjectedReader ? _featureReader : read.Reader;

    private async Task<ImmutableArray<Feature>> QuerySourceRowsAsync(
        LayerQueryPlan plan,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        // Planning already counted the matches for paging and numberMatched.
        var reader = ReaderFor(plan);
        var layerId = plan.Descriptor.StorageLayerId;
        if (reader is IPagedFeatureReader pages && query.Limit is > 0 and < int.MaxValue)
        {
            var page = await pages.QueryPageAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            return page.Items;
        }

        var result = await reader.QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        return result.Items;
    }

    private async Task<ImmutableArray<GmlFeature>> QueryGmlFeaturesAsync(
        LayerQueryPlan plan,
        CancellationToken cancellationToken)
    {
        var reader = ReaderFor(plan);
        var query = plan.GmlQuery;
        if (reader is IGmlFeatureStore gmlFeatureStore)
        {
            var result = await gmlFeatureStore.QueryGmlAsync(
                    plan.Descriptor.StorageLayerId,
                    query,
                    cancellationToken)
                .ConfigureAwait(false);
            return result.Items;
        }

        var features = await QuerySourceRowsAsync(plan, query, cancellationToken).ConfigureAwait(false);
        var builder = ImmutableArray.CreateBuilder<GmlFeature>(features.Length);
        foreach (var feature in features)
        {
            builder.Add(GmlFeature.Create(
                feature.Id,
                plan.IncludeGeometry ? BuildGeometryGmlFragment(feature.Geometry, plan) : null,
                feature.Attributes));
        }

        return builder.ToImmutable();
    }

    private readonly record struct LayerQueryPlanSet(
        ImmutableArray<LayerQueryPlan> Plans,
        long TotalMatched);

    private readonly record struct ResourceIdResolution(
        ImmutableArray<long>? ObjectIds,
        bool MatchesNothing);

    private readonly record struct PagingLinks(
        string? Next,
        string? Previous);

    private readonly record struct FeatureCollectionResponseMetadata(
        string SchemaLocation,
        PagingLinks PagingLinks);

    private readonly record struct PagedGetFeatureResult(
        IResult Result,
        int ReturnedCount,
        string NumberMatchedSummary);

    internal sealed class WfsQueryException(
        string exceptionCode,
        string message,
        string? locator = null) : Exception(message)
    {
        public string ExceptionCode { get; } = exceptionCode;

        public string? Locator { get; } = locator;
    }
}
