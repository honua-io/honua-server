// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Db.GeoServicesRest.Features.FeatureStore;

internal sealed class GeoServicesRestFeatureStore : IFeatureDataProvider, IFeatureReader, IBindableFeatureDataProvider
{
    private static readonly ActivitySource _activitySource = new("Honua.GeoServicesRest");

    private static readonly FeatureProviderCapabilities _capabilities = new()
    {
        SupportsQuery = true,
        SupportsCount = true,
        SupportsExtent = true,
        SupportsStatistics = false,
        Edits = FeatureProviderEditCapabilities.ReadOnly,
        Outputs = new FeatureProviderOutputCapabilities
        {
            SupportsStreamingGeoJson = false,
            SupportsNativeMvt = false,
            SupportsNativeFlatGeobuf = false,
            SupportsNativeGeobuf = false,
            SupportsNativeGml = false
        }
    };

    internal const int DefaultPageSize = 2000;

    internal const int MaxAccumulatedFeatures = 100_000;

    internal const long MaxAccumulatedBytes = 128L * 1024 * 1024;

    // 100,000 + 1 so callers probing for exceededTransferLimit with Limit = MaxNonStreamingObjectIds + 1
    // still observe the +1 sentinel while unbounded queries remain bounded well below 20M IDs.
    internal const int MaxAccumulatedObjectIds = 100_001;

    private const int MaxPageIterations = 10_000;

    private readonly IGeoServicesRestFeatureClient _client;
    private readonly ILogger<GeoServicesRestFeatureStore> _logger;
    private readonly FeatureProviderBinding? _binding;
    private readonly LayerReadSecurityResolver _readSecurity;

    public GeoServicesRestFeatureStore(
        IGeoServicesRestFeatureClient client,
        ILogger<GeoServicesRestFeatureStore> logger,
        LayerReadSecurityResolver readSecurity)
        : this(client, logger, readSecurity, binding: null)
    {
    }

    private GeoServicesRestFeatureStore(
        IGeoServicesRestFeatureClient client,
        ILogger<GeoServicesRestFeatureStore> logger,
        LayerReadSecurityResolver readSecurity,
        FeatureProviderBinding? binding)
    {
        _readSecurity = readSecurity ?? throw new ArgumentNullException(nameof(readSecurity));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _binding = binding;
    }

    public string ProviderName => DataProviderNames.GeoServicesRest;

    public FeatureProviderCapabilities Capabilities => _capabilities;

    public IFeatureReader Reader => this;

    public IFeatureWriter? Writer => null;

    public IFeatureReader CreateReaderForBinding(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return new GeoServicesRestFeatureStore(_client, _logger, _readSecurity, binding);
    }

    public async Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        var query = new FeatureQuery
        {
            ObjectIds = [featureId],
            Limit = 1
        };
        var result = await QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        return result.Items.Length == 0 ? null : result.Items[0];
    }

    public async Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var context = await ResolveBindingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var authHeader = GeoServicesRestQueryParameters.BuildAuthorizationHeader(context.ServiceLocation.Token);

        // One span for the whole federated query, not one per page: the loop below can
        // issue up to MaxPageIterations outbound HTTP calls, and a child span per page
        // would itself become a cardinality/performance problem.
        using var activity = _activitySource.StartActivity("honua.arcgisrest.query", ActivityKind.Client);
        activity?.SetTag("honua.arcgisrest.service_url", context.ServiceLocation.ServiceUrl);
        activity?.SetTag("honua.arcgisrest.layer_id", context.GeoServicesLayerId);

        var geometryType = ResolveDeclaredGeometryType(context.Resource);
        var items = ImmutableArray.CreateBuilder<Feature>();
        var pageCount = 0;

        // The caller-supplied paging window. The upstream service truncates each
        // /query response at its own maxRecordCount (commonly 1000–2000) and flags
        // exceededTransferLimit; a single request therefore surfaces only the first
        // page. Loop on resultOffset until the upstream stops flagging more results
        // (or the caller's explicit limit is satisfied) so SupportsQuery=true does
        // not silently truncate large result sets.
        var baseOffset = query.Offset is int o && o > 0 ? o : 0;
        if (query.Limit is <= 0)
        {
            var emptyCountUrl = GeoServicesRestQueryParameters.BuildCountUrl(
                context.ServiceLocation.ServiceUrl,
                context.GeoServicesLayerId,
                query);
            var emptyCountResponse = await _client.QueryCountAsync(emptyCountUrl, authHeader, cancellationToken).ConfigureAwait(false);
            EnsureNoUpstreamError(emptyCountResponse.Error);
            var matched = Math.Max(0L, emptyCountResponse.Count);
            var moreAvailable = matched > baseOffset;

            RecordQueryTags(activity, 0, 0);
            GeoServicesRestFeatureStoreLog.QueryPagesFetched(_logger, context.GeoServicesLayerId, 0, 0);

            return QueryResult<Feature>.Create(matched, ImmutableArray<Feature>.Empty, moreAvailable);
        }

        var requestedLimit = query.Limit is int l && l > 0 ? l : (int?)null;
        var effectiveLimit = requestedLimit is int cappedLimit
            ? Math.Min(cappedLimit, MaxAccumulatedFeatures)
            : MaxAccumulatedFeatures;

        var pageOrder = ResolvePageOrder(query, context.Resource);
        var projectionPlan = BuildAttributeProjectionPlan(query, context.Resource);
        string? objectIdFieldName = null;
        var exceededTransferLimit = false;
        var pageOffset = baseOffset;
        long accumulatedBytes = 0;

        for (var iteration = 0; iteration < MaxPageIterations; iteration++)
        {
            // Cap the page to the remaining budget (caller limit or cumulative feature ceiling),
            // so an explicit limit is honored and the loop never accumulates unbounded features.
            var remaining = effectiveLimit - items.Count;
            if (remaining <= 0)
            {
                break;
            }

            var pageSize = Math.Min(remaining, DefaultPageSize);
            var pageQuery = projectionPlan.UpstreamQuery with { OrderBy = pageOrder, Offset = pageOffset, Limit = pageSize };
            var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(
                context.ServiceLocation.ServiceUrl,
                context.GeoServicesLayerId,
                pageQuery);

            var response = await _client.QueryAsync(url, authHeader, cancellationToken).ConfigureAwait(false);
            pageCount++;
            EnsureNoUpstreamError(response.Error);

            // The object-id field name only needs resolving once; later pages echo
            // the same wire field (or none at all on a returnGeometry-only page).
            objectIdFieldName ??= ResolveObjectIdFieldName(response.ObjectIdFieldName, context.Resource);
            var projectionOptions = new FeatureProjectionOptions
            {
                ObjectIdFieldName = objectIdFieldName,
                GeometryType = geometryType,
                AttributeMode = projectionPlan.AttributeMode,
                StripInjectedObjectIdField = projectionPlan.StripInjectedObjectIdField
            };

            var pageLength = response.Features is { Length: > 0 } ? response.Features.Length : 0;
            var takeCount = Math.Min(pageLength, remaining);
            var trimmedOversizedPage = pageLength > remaining;
            if (takeCount > 0)
            {
                for (var i = 0; i < takeCount; i++)
                {
                    var projected = ProjectFeature(response.Features![i], projectionOptions);
                    accumulatedBytes += EstimateFeatureBytes(projected);
                    if (accumulatedBytes > MaxAccumulatedBytes)
                    {
                        throw new InvalidOperationException(
                            $"GeoServices REST query exceeded the cumulative {MaxAccumulatedBytes}-byte memory limit across {pageCount} page(s).");
                    }

                    items.Add(projected);
                }
            }

            exceededTransferLimit = response.ExceededTransferLimit || trimmedOversizedPage;

            // Stop when the upstream reports no further results, returned an empty page
            // (guards against an infinite loop if a hostile/buggy upstream keeps flagging
            // exceededTransferLimit without advancing), or filled the remaining budget.
            if (!exceededTransferLimit || pageLength == 0 || trimmedOversizedPage)
            {
                break;
            }

            if (pageOffset > int.MaxValue - pageLength)
            {
                break;
            }

            pageOffset += pageLength;
        }

        var built = items.ToImmutable();

        // When the loop drained every matching record (the final page did not flag
        // exceededTransferLimit) the materialized count is the true total. When a
        // caller-supplied limit stopped the loop early while more records remain,
        // issue a returnCountOnly request so callers
        // (SearchEndpoints.ExecuteSearchAcrossPublicationsAsync, OGC Features
        // next-link computation) can report an accurate numberMatched.
        long totalCount;
        if (!exceededTransferLimit && !(built.Length == 0 && baseOffset > 0))
        {
            totalCount = (long)baseOffset + built.Length;
        }
        else
        {
            var countUrl = GeoServicesRestQueryParameters.BuildCountUrl(
                context.ServiceLocation.ServiceUrl,
                context.GeoServicesLayerId,
                query);
            var countResponse = await _client.QueryCountAsync(countUrl, authHeader, cancellationToken).ConfigureAwait(false);
            EnsureNoUpstreamError(countResponse.Error);
            totalCount = countResponse.Count;
        }

        RecordQueryTags(activity, pageCount, built.Length);
        GeoServicesRestFeatureStoreLog.QueryPagesFetched(_logger, context.GeoServicesLayerId, pageCount, built.Length);

        return QueryResult<Feature>.Create(totalCount, built, exceededTransferLimit);
    }

    private static void RecordQueryTags(Activity? activity, int pageCount, int featureCount)
    {
        activity?.SetTag("honua.arcgisrest.page_count", pageCount);
        activity?.SetTag("honua.arcgisrest.feature_count", featureCount);
    }

    public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        // The provider does not advertise native FlatGeobuf; return null so the
        // calling adapter falls back to the shared in-process formatter.
        return Task.FromResult<byte[]?>(null);
    }

    public async Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var context = await ResolveBindingAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (query.Limit is <= 0)
        {
            // Validate query constraints even on Limit <= 0 so unsupported filters and field masks fail closed.
            _ = GeoServicesRestQueryParameters.BuildObjectIdsUrl(
                context.ServiceLocation.ServiceUrl,
                context.GeoServicesLayerId,
                query);
            return ImmutableArray<long>.Empty;
        }

        var authHeader = GeoServicesRestQueryParameters.BuildAuthorizationHeader(context.ServiceLocation.Token);

        // Determine the total matching count first so paging does not depend on comparing
        // each page against the hardcoded DefaultPageSize sentinel — which breaks when the
        // upstream's maxRecordCount < DefaultPageSize and every page looks "short" even
        // though more records remain.
        var totalCount = await CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        if (totalCount <= 0)
        {
            return ImmutableArray<long>.Empty;
        }

        var baseOffset = query.Offset is int o && o > 0 ? o : 0;
        var requestedLimit = query.Limit is int l && l > 0 ? l : (int?)null;

        // Cap accumulation at the lesser of total known count, caller limit, and the
        // provider's object-id ceiling. Do NOT pre-allocate the builder from the untrusted
        // upstream count (e.g. {"count": 2147483647} would attempt a ~16 GB allocation).
        var availableCount = totalCount - baseOffset;
        if (availableCount <= 0)
        {
            return ImmutableArray<long>.Empty;
        }

        var targetCount = requestedLimit.HasValue
            ? (int)Math.Min(Math.Min(requestedLimit.Value, availableCount), MaxAccumulatedObjectIds)
            : (int)Math.Min(availableCount, MaxAccumulatedObjectIds);

        if (targetCount <= 0)
        {
            return ImmutableArray<long>.Empty;
        }

        var ids = ImmutableArray.CreateBuilder<long>(Math.Min(targetCount, DefaultPageSize));
        var pageOffset = baseOffset;
        var pageOrder = ResolvePageOrder(query, context.Resource);

        for (var iteration = 0; iteration < MaxPageIterations && ids.Count < targetCount; iteration++)
        {
            var remaining = targetCount - ids.Count;
            var pageQuery = query with { OrderBy = pageOrder, Offset = pageOffset, Limit = Math.Min(remaining, DefaultPageSize) };
            var url = GeoServicesRestQueryParameters.BuildObjectIdsUrl(
                context.ServiceLocation.ServiceUrl,
                context.GeoServicesLayerId,
                pageQuery);

            var response = await _client.QueryObjectIdsAsync(url, authHeader, cancellationToken).ConfigureAwait(false);
            EnsureNoUpstreamError(response.Error);

            var pageLength = response.ObjectIds is { Length: > 0 } ? response.ObjectIds.Length : 0;
            if (pageLength == 0)
            {
                // Upstream returned nothing — stop to avoid infinite loop.
                break;
            }

            if (pageLength <= remaining)
            {
                ids.AddRange(response.ObjectIds!);
            }
            else
            {
                for (var i = 0; i < remaining; i++)
                {
                    ids.Add(response.ObjectIds![i]);
                }

                break;
            }

            if (pageOffset > int.MaxValue - pageLength)
            {
                break;
            }

            pageOffset += pageLength;
        }

        var effectiveCap = requestedLimit is int cap
            ? Math.Min(cap, MaxAccumulatedObjectIds)
            : MaxAccumulatedObjectIds;
        if (ids.Count > effectiveCap)
        {
            // Trim any overrun from the final full page down to the effective cap.
            return ids.ToImmutable()[..effectiveCap];
        }

        return ids.Count == 0 ? ImmutableArray<long>.Empty : ids.ToImmutable();
    }

    public async Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
    {
        var context = await ResolveBindingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var authHeader = GeoServicesRestQueryParameters.BuildAuthorizationHeader(context.ServiceLocation.Token);
        var url = GeoServicesRestQueryParameters.BuildCountUrl(
            context.ServiceLocation.ServiceUrl,
            context.GeoServicesLayerId,
            query);

        var response = await _client.QueryCountAsync(url, authHeader, cancellationToken).ConfigureAwait(false);
        EnsureNoUpstreamError(response.Error);
        return response.Count;
    }

    public async Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
    {
        var context = await ResolveBindingAsync(layerId, cancellationToken).ConfigureAwait(false);
        var effectiveQuery = query ?? new FeatureQuery();
        var authHeader = GeoServicesRestQueryParameters.BuildAuthorizationHeader(context.ServiceLocation.Token);
        var url = GeoServicesRestQueryParameters.BuildExtentUrl(
            context.ServiceLocation.ServiceUrl,
            context.GeoServicesLayerId,
            effectiveQuery);

        var response = await _client.QueryExtentAsync(url, authHeader, cancellationToken).ConfigureAwait(false);
        EnsureNoUpstreamError(response.Error);

        if (response.Extent is not { Xmin: double minX, Ymin: double minY, Xmax: double maxX, Ymax: double maxY }
            || !double.IsFinite(minX)
            || !double.IsFinite(minY)
            || !double.IsFinite(maxX)
            || !double.IsFinite(maxY))
        {
            return null;
        }

        var srid = ResolveSrid(response.Extent.SpatialReference, context.Resource);
        return FeatureExtent.Create(minX, minY, maxX, maxY, srid);
    }

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryStatisticsAsync), layerId);

    public Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(GetTemporalExtentAsync), layerId);

    public async Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
    {
        var countTask = CountAsync(layerId, new FeatureQuery(), cancellationToken);
        var extentTask = GetExtentAsync(layerId, null, cancellationToken);
        await Task.WhenAll(countTask, extentTask).ConfigureAwait(false);

        return new EstimateResult
        {
            EstimatedCount = await countTask.ConfigureAwait(false),
            Extent = await extentTask.ConfigureAwait(false)
        };
    }

    public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
        int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryTopFeaturesAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
        int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryDateBinsAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
        int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryBinsAsync), layerId);

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
        int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
        => throw NotSupported(nameof(QueryH3Async), layerId);

    private async Task<ResolvedBinding> ResolveBindingAsync(int layerId, CancellationToken cancellationToken)
    {
        var resolved = ResolveBinding(layerId);
        await _readSecurity
            .EnsureNoUnenforcedPolicyAsync("ArcGIS REST", layerId, resolved.Resource, rejectPermanentFilter: true, cancellationToken)
            .ConfigureAwait(false);

        return resolved;
    }

    private ResolvedBinding ResolveBinding(int layerId)
    {
        var binding = _binding
            ?? throw new InvalidOperationException(
                "ArcGIS REST provider reads require a Metadata v2 provider binding; route requests through FeatureProviderQueryRouter.");

        if (binding.StorageLayerId != layerId)
        {
            throw new InvalidOperationException(
                $"ArcGIS REST provider binding targets storage layer {binding.StorageLayerId}, not requested layer {layerId}.");
        }

        if (!string.IsNullOrWhiteSpace(binding.StorageMapping.LayerDiscriminatorColumn))
        {
            var column = binding.StorageMapping.LayerDiscriminatorColumn.Trim();
            var value = binding.StorageMapping.LayerDiscriminatorValue?.ToString(CultureInfo.InvariantCulture) ?? "(missing)";
            throw new NotSupportedException(
                $"GeoServices REST layer {layerId} declares storage layer discriminator '{column}' = {value}, "
                + "but this provider cannot enforce a shared-table discriminator. Remove layerDiscriminatorColumn "
                + "from the Metadata v2 storage binding, or bind the layer to a dedicated upstream layer.");
        }

        var location = GeoServicesRestServiceLocator.Resolve(binding.Connection);
        var arcGisLayerId = ResolveGeoServicesLayerId(binding, layerId);
        return new ResolvedBinding(location, arcGisLayerId, binding.Resource);
    }

    private static int ResolveGeoServicesLayerId(FeatureProviderBinding binding, int defaultLayerId)
    {
        // Storage binding options may carry an explicit `arcgisLayerId` when the
        // Honua catalog re-numbers layers. When absent, the canonical
        // StorageLayerId already lines up with the GSR layer index — both
        // are zero-based integers on the same axis.
        if (binding.StorageBinding.Options.TryGetValue("arcgisLayerId", out var raw))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var fromNumber))
            {
                return fromNumber;
            }

            if (raw.ValueKind == JsonValueKind.String
                && int.TryParse(raw.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var fromString))
            {
                return fromString;
            }
        }

        return defaultLayerId;
    }

    private static MetadataV2GeometryType ResolveDeclaredGeometryType(MetadataV2Object resource)
        => resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;

    // The upstream service promises no order of its own, so its pages could repeat or skip rows. Distinct
    // rows carry no object id to order by.
    private static ImmutableArray<OrderByClause>? ResolvePageOrder(FeatureQuery query, MetadataV2Object resource)
    {
        if (query.Distinct || ResolveObjectIdFieldName(wireField: null, resource) is not { } objectId)
        {
            return query.OrderBy;
        }

        if (query.OrderBy is not { IsDefaultOrEmpty: false } callerOrder)
        {
            return [new OrderByClause(objectId, ascending: true)];
        }

        if (callerOrder.Any(clause => clause.Field.Equals(objectId, StringComparison.OrdinalIgnoreCase)))
        {
            return callerOrder;
        }

        return callerOrder.Add(new OrderByClause(objectId, ascending: true));
    }

    private static string? ResolveObjectIdFieldName(string? wireField, MetadataV2Object resource)
    {
        if (!string.IsNullOrWhiteSpace(wireField))
        {
            return wireField;
        }

        var primary = resource.SchemaFields.FirstOrDefault(field =>
            field.SemanticRoles.Any(role => role.Equals("id.primary", StringComparison.OrdinalIgnoreCase)));
        return primary?.Name;
    }

    private static int ResolveSrid(GeoServicesRestSpatialReference? sr, MetadataV2Object resource)
    {
        if (sr is { Wkid: int wkid } && wkid > 0)
        {
            return sr.LatestWkid is int latest && latest > 0 ? latest : wkid;
        }

        return resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
    }

    private static long EstimateFeatureBytes(Feature feature)
    {
        long bytes = 128;
        if (feature.Geometry is { Length: > 0 } geometry)
        {
            bytes += geometry.Length;
        }

        foreach (var kvp in feature.Attributes)
        {
            bytes += 32 + ((long)kvp.Key.Length * sizeof(char));
            bytes += kvp.Value switch
            {
                null => 0,
                string text => (long)text.Length * sizeof(char),
                byte[] blob => blob.Length,
                _ => 16
            };
        }

        return bytes;
    }

    private static AttributeProjectionPlan BuildAttributeProjectionPlan(FeatureQuery query, MetadataV2Object resource)
    {
        var excludeAttributes = query.ExcludeAttributes || query.OutFields is { IsDefault: false, IsEmpty: true };
        if (query.Distinct)
        {
            var mode = excludeAttributes ? AttributeProjectionMode.StripAll : AttributeProjectionMode.PreserveAll;
            return new AttributeProjectionPlan(query, mode, StripInjectedObjectIdField: null);
        }

        var declaredObjectIdField = ResolveObjectIdFieldName(wireField: null, resource);
        if (excludeAttributes)
        {
            var upstreamQuery = declaredObjectIdField is null
                ? query
                : query with { ExcludeAttributes = false, OutFields = [declaredObjectIdField] };
            return new AttributeProjectionPlan(upstreamQuery, AttributeProjectionMode.StripAll, StripInjectedObjectIdField: null);
        }

        if (query.OutFields is { IsDefaultOrEmpty: false } requestedFields
            && declaredObjectIdField is not null
            && !requestedFields.Any(field => field.Equals(declaredObjectIdField, StringComparison.OrdinalIgnoreCase)))
        {
            return new AttributeProjectionPlan(
                query with { OutFields = requestedFields.Add(declaredObjectIdField) },
                AttributeProjectionMode.StripInjectedObjectId,
                declaredObjectIdField);
        }

        return new AttributeProjectionPlan(query, AttributeProjectionMode.PreserveAll, StripInjectedObjectIdField: null);
    }

    private static Feature ProjectFeature(
        GeoServicesRestFeature source,
        FeatureProjectionOptions options)
    {
        var attributes = options.AttributeMode == AttributeProjectionMode.StripAll || source.Attributes is not { Count: > 0 }
            ? ImmutableDictionary<string, object?>.Empty
            : ProjectAttributes(source.Attributes, options.StripInjectedObjectIdField);

        var id = ResolveObjectId(source.Attributes, options.ObjectIdFieldName);
        var wkb = GeoServicesJsonWkbWriter.Write(source.Geometry, options.GeometryType);

        return Feature.Create(id, wkb, attributes);
    }

    private static long ResolveObjectId(IReadOnlyDictionary<string, JsonElement>? attributes, string? objectIdFieldName)
    {
        if (attributes is null || string.IsNullOrWhiteSpace(objectIdFieldName))
        {
            return 0;
        }

        if (!TryLookupCaseInsensitive(attributes, objectIdFieldName, out var element))
        {
            return 0;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var asLong) => asLong,
            JsonValueKind.String when long.TryParse(element.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0
        };
    }

    private static bool TryLookupCaseInsensitive(IReadOnlyDictionary<string, JsonElement> attributes, string fieldName, out JsonElement value)
    {
        if (attributes.TryGetValue(fieldName, out value))
        {
            return true;
        }

        foreach (var kvp in attributes.Where(kvp => kvp.Key.Equals(fieldName, StringComparison.OrdinalIgnoreCase)))
        {
            value = kvp.Value;
            return true;
        }

        value = default;
        return false;
    }

    private static ImmutableDictionary<string, object?> ProjectAttributes(
        IReadOnlyDictionary<string, JsonElement> attributes,
        string? excludedField)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
        foreach (var kvp in attributes)
        {
            if (excludedField is not null && kvp.Key.Equals(excludedField, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            builder[kvp.Key] = ProjectAttributeValue(kvp.Value);
        }

        return builder.ToImmutable();
    }

    private static object? ProjectAttributeValue(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetInt64(out var asLong) => asLong,
            JsonValueKind.Number when value.TryGetDouble(out var asDouble) => asDouble,
            JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
            _ => value.GetRawText()
        };

    internal static bool IsTransientUpstreamErrorCode(int code)
        => code >= 500 || code is 408 or 429 or 498 or 499;

    private static void EnsureNoUpstreamError(GeoServicesRestError? error)
    {
        if (error is null)
        {
            return;
        }

        // Include the upstream message so diagnostics do not require reproducing the request.
        // The message is internal-facing; shared error mapping prevents it from being leaked
        // to HTTP clients.
        var detail = string.IsNullOrWhiteSpace(error.Message)
            ? string.Empty
            : $": {error.Message}";
        var message = $"GeoServices REST service returned error {error.Code}{detail}";

        if (IsTransientUpstreamErrorCode(error.Code))
        {
            throw new ServiceUnavailableException(message, ServiceUnavailableException.DefaultRetryAfterSeconds);
        }

        throw new InvalidOperationException(message);
    }

    private static NotSupportedException NotSupported(string operation, int layerId)
        => new($"ArcGIS REST provider does not support '{operation}' for layer {layerId} in this slice.");

    private enum AttributeProjectionMode
    {
        PreserveAll,
        StripAll,
        StripInjectedObjectId
    }

    private readonly record struct AttributeProjectionPlan(
        FeatureQuery UpstreamQuery,
        AttributeProjectionMode AttributeMode,
        string? StripInjectedObjectIdField);

    private readonly record struct FeatureProjectionOptions
    {
        public string? ObjectIdFieldName { get; init; }
        public MetadataV2GeometryType GeometryType { get; init; }
        public AttributeProjectionMode AttributeMode { get; init; }
        public string? StripInjectedObjectIdField { get; init; }
    }

    private readonly record struct ResolvedBinding(
        GeoServicesRestServiceLocation ServiceLocation,
        int GeoServicesLayerId,
        MetadataV2Object Resource);
}
