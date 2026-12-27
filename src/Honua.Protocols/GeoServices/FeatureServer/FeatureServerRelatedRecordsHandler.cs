// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed class FeatureServerRelatedRecordsHandler(
    FeatureServerRelatedRecordsDependencies dependencies,
    ILogger<FeatureServerRelatedRecordsHandler> logger,
    IGeometryOperationService? geometryOperationService = null)
{
    private readonly IResourceValidator _resourceValidator = dependencies?.ResourceValidator
        ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly IFeatureServerQueryServices _queryServices = dependencies.QueryServices;
    private readonly IRelatedRecordsService _relatedRecordsService = dependencies.RelatedRecordsService;
    private readonly IFilterExpressionService _filterExpressionService = dependencies.FilterExpressionService;
    private readonly IHttpContextAccessor _httpContextAccessor = dependencies.HttpContextAccessor;
    private readonly ILogger<FeatureServerRelatedRecordsHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<IResult> HandleQueryRelatedRecordsAsync(
        string serviceId,
        int layerId,
        QueryRelatedRecordsParameters queryParams,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var httpContext = _httpContextAccessor.HttpContext!;
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var objectIdSample = BuildObjectIdSample(queryParams.ObjectIds);
                FeatureServerLog.RelatedRecordsQueryRequested(
                    _logger,
                    serviceId,
                    layerId,
                    queryParams.ObjectIds.Length,
                    objectIdSample,
                    queryParams.RelationshipId);
            }

            var protocol = requiredProtocol ?? ServiceProtocols.FeatureServer;
            var resourceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
                _resourceValidator,
                serviceId,
                layerId,
                httpContext,
                _logger,
                protocol,
                cancellationToken);
            if (!resourceValidationResult.IsValid)
            {
                return resourceValidationResult.ErrorResult!;
            }

            var service = resourceValidationResult.Service!;
            var publication = resourceValidationResult.Publication!;
            var resource = resourceValidationResult.Resource!;
            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                httpContext, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var snapshotProvider = httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var sourceStorageLayerId = ResolveStorageLayerId(snapshot, publication, resource);
            if (sourceStorageLayerId is null)
            {
                return StandardErrorHelpers.CreateNotFound(httpContext,
                    $"Layer '{resource.Metadata.Name ?? layerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
            }

            // Validate required parameters (these should already be validated by parameter parsing)
            var (sourceGlobalIdField, selectorError) = ValidateSourceSelectors(httpContext, resource, queryParams);
            if (selectorError is not null)
            {
                return selectorError;
            }

            var visibleRelationships = (await CallerVisibleSchema.HideMaskedFieldsAsync(
                httpContext, resource, cancellationToken).ConfigureAwait(false)).Relationships;
            var relationship = visibleRelationships.FirstOrDefault(r => ResolveRelationshipId(r) == queryParams.RelationshipId);
            if (relationship is null)
            {
                FeatureServerLog.RelationshipNotFound(_logger, layerId, queryParams.RelationshipId);
                return StandardErrorHelpers.CreateNotFound(httpContext,
                    $"Relationship {queryParams.RelationshipId} not found for layer {layerId}");
            }

            // Apply limits enforcement
            RelatedRecordsValidationResult limitValidationResult = _queryServices.ValidateRelatedRecordsLimits(queryParams);
            if (!limitValidationResult.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "Query parameters exceed configured limits",
                    [limitValidationResult.ErrorMessage!]);
            }

            QueryRelatedRecordsParameters validatedParams = limitValidationResult.ValidatedParameters!;
            if (!FeatureServerEndpoints.TryValidateOutputFormat(
                validatedParams.F,
                FeatureServerEndpoints.JsonOnlyFormats,
                out _,
                out var formatError))
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "Invalid query parameters",
                    [formatError ?? "Output format is not supported."]);
            }

            if (!TryValidateUnsupportedRelatedRecordsParameters(validatedParams, out var unsupportedError))
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "Unsupported query parameters",
                    [unsupportedError!]);
            }

            // Get related layer information
            if (!TryResolveRelatedResource(
                    new(snapshot, service, relationship, httpContext) { Protocol = protocol },
                    out var relatedResource,
                    out var relatedPublication,
                    out var relatedLayerId))
            {
                FeatureServerLog.LayerNotFound(_logger, serviceId, relatedLayerId);
                return StandardErrorHelpers.CreateNotFound(httpContext,
                    $"Related layer {relatedLayerId} not found in service '{service.EffectivePublicName}'");
            }

            var resolvedRelatedResource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                httpContext, relatedResource!, cancellationToken).ConfigureAwait(false);
            var resolvedRelatedPublication = relatedPublication!;

            accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                httpContext, resolvedRelatedResource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var relatedStorageLayerId = ResolveStorageLayerId(snapshot, resolvedRelatedPublication, resolvedRelatedResource);
            if (relatedStorageLayerId is null)
            {
                return StandardErrorHelpers.CreateNotFound(httpContext,
                    $"Related layer {relatedLayerId} is not bound to a storage layer.");
            }

            // Parse and validate orderByFields against the RELATED layer schema (the
            // ordering applies to the related records, not the source layer). Invalid
            // or unknown fields surface as a 400, matching the layer /query contract.
            ImmutableArray<OrderByClause>? relatedOrderBy;
            try
            {
                relatedOrderBy = CallerOrderByFields.ParseCallerOrderBy(
                    validatedParams.OrderByFields,
                    resolvedRelatedResource);
            }
            catch (InvalidOperationException ex)
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "Invalid query parameters",
                    [ex.Message]);
            }

            var lookup = new SourceGlobalIdLookup
            {
                Layer = new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = sourceStorageLayerId.Value,
                    Snapshot = snapshot
                },
                GlobalIdField = sourceGlobalIdField,
                QueryParams = queryParams
            };
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            var sources = await ResolveSourceFeaturesAsync(httpContext, lookup, cancellationToken).ConfigureAwait(false);
            var sourceStorageIds = sources.Select(static source => source.StorageId).OfType<long>().Distinct().ToArray();
            var outputSrid = await _queryServices.ResolveSridAsync(validatedParams.OutSr, null, cancellationToken);
            if (!string.IsNullOrWhiteSpace(validatedParams.OutSr) && !outputSrid.HasValue)
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "Invalid output spatial reference",
                    [$"Unsupported outSR value: {validatedParams.OutSr}"]);
            }

            outputSrid ??= string.Equals(requiredProtocol, "MapServer", StringComparison.OrdinalIgnoreCase)
                ? Honua.Protocols.GeoServices.MapServer.MapServerEndpoints.CachedMapSpatialReferenceId
                : resolvedRelatedResource.ReadSrid();

            SqlFragment? sqlFilter = null;
            if (!string.IsNullOrWhiteSpace(validatedParams.Where))
            {
                var parseResult = GeoServicesWhereClause.Parse(_filterExpressionService, resolvedRelatedResource, validatedParams.Where);
                if (!parseResult.IsSuccess)
                {
                    return StandardErrorHelpers.CreateBadRequest(httpContext,
                        ErrorMessages.Validation.InvalidParameter,
                        [parseResult.ErrorMessage ?? "Invalid filter syntax."]);
                }

                if (parseResult.Expression != null)
                {
                    var translationResult = _filterExpressionService.Translate(
                        parseResult.Expression, resolvedRelatedResource.WithoutHiddenSchemaFields());
                    if (!translationResult.IsSuccess)
                    {
                        return StandardErrorHelpers.CreateBadRequest(httpContext,
                            ErrorMessages.Validation.InvalidParameter,
                            [translationResult.ErrorMessage ?? "Invalid filter syntax."]);
                    }

                    sqlFilter = translationResult.SqlFilter;
                }
            }

            // Build related query from validated parameters
            RelatedQuery relatedQuery = _relatedRecordsService.BuildRelatedQuery(
                validatedParams,
                sourceStorageIds,
                relationship,
                relatedStorageLayerId.Value,
                sqlFilter)
                with
            { OrderBy = relatedOrderBy, RelatedPublication = resolvedRelatedPublication };

            // Execute related query (skip storage call when no visible source row matched)
            QueryResult<Feature> result = sourceStorageIds.Length == 0
                ? QueryResult<Feature>.Empty()
                : await _relatedRecordsService.ExecuteRelatedQueryAsync(sourceStorageLayerId.Value, relatedQuery, cancellationToken);

            // Related storage queries return source coordinates. Reproject the WKB,
            // rather than only labeling those coordinates with the requested outSR.
            var sourceSrid = resolvedRelatedResource.ReadSrid();
            if (validatedParams.ReturnGeometry && !validatedParams.ReturnCountOnly &&
                sourceSrid is int sourceSpatialReference &&
                outputSrid.HasValue && outputSrid.Value != sourceSpatialReference)
            {
                var projected = ImmutableArray.CreateBuilder<Feature>(result.Items.Length);
                foreach (var feature in result.Items)
                {
                    if (feature.Geometry is { Length: > 0 } geometry)
                    {
                        if (geometryOperationService is null)
                        {
                            return StandardErrorHelpers.CreateBadRequest(httpContext,
                                "Geometry reprojection is not supported by this data provider.");
                        }

                        projected.Add(feature with
                        {
                            Geometry = await geometryOperationService.ProjectAsync(
                                geometry, sourceSpatialReference, outputSrid.Value, cancellationToken).ConfigureAwait(false)
                        });
                    }
                    else
                    {
                        projected.Add(feature);
                    }
                }

                result = result with { Items = projected.MoveToImmutable() };
            }

            // Group results by origin object ID
            var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resolvedRelatedResource);
            var grouped = _relatedRecordsService.GroupRelatedRecords(
                result,
                sourceStorageIds,
                relationship,
                objectIdFieldName,
                validatedParams.ReturnGeometry,
                outputSrid,
                validatedParams.ReturnZ,
                validatedParams.ReturnM,
                validatedParams.GeometryPrecision,
                validatedParams.MaxAllowableOffset,
                relatedQuery.OutFields,
                resolvedRelatedResource,
                validatedParams.ReturnCountOnly);

            var relatedRecordGroups = validatedParams.ReturnCountOnly
                ? CountRelatedRecordsBySource(sources, grouped.Groups)
                : ListRelatedRecordsBySource(sources, grouped.Groups);

            // Build response. Per the GSR queryRelatedRecords contract, the field
            // schema / object-id field / geometry metadata are emitted once at the
            // top level and each group carries a flat relatedRecords array.
            var response = new QueryRelatedRecordsResponse
            {
                ObjectIdFieldName = grouped.ObjectIdFieldName,
                Fields = grouped.Fields,
                GeometryType = grouped.GeometryType,
                SpatialReference = grouped.SpatialReference,
                HasZ = grouped.HasZ,
                HasM = grouped.HasM,
                ExceededTransferLimit = result.HasMoreResults,
                RelatedRecordGroups = relatedRecordGroups
            };

            var totalRelatedRecords = relatedRecordGroups.Sum(g => g.RelatedRecords?.Length ?? 0);
            FeatureServerLog.RelatedRecordsQueryCompleted(_logger, serviceId, layerId,
                totalRelatedRecords, relatedRecordGroups.Length);

            return Results.Json(response, FeatureServerJsonContext.Default.QueryRelatedRecordsResponse, contentType: "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceNotFoundException ex)
        {
            FeatureServerLog.RelatedRecordsQueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            return StandardErrorHelpers.CreateFromException(_httpContextAccessor.HttpContext!, ex);
        }
        catch (Honua.Core.Exceptions.ValidationException ex)
        {
            FeatureServerLog.RelatedRecordsQueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            return StandardErrorHelpers.CreateFromException(_httpContextAccessor.HttpContext!, ex);
        }
        catch (InvalidOperationException ex)
        {
            FeatureServerLog.RelatedRecordsQueryFailed(_logger, serviceId, layerId, ex.Message, ex);

            var httpContext = _httpContextAccessor.HttpContext!;
            if (IsClientSafeInvalidOperation(ex))
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext, "Invalid query parameters");
            }

            return StandardErrorHelpers.CreateInternalServerError(httpContext, "Related records query execution failed");
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            FeatureServerLog.RelatedRecordsQueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            return StandardErrorHelpers.CreateFromException(_httpContextAccessor.HttpContext!, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureServerLog.RelatedRecordsQueryFailed(_logger, serviceId, layerId, ex.Message, ex);

            var httpContext = _httpContextAccessor.HttpContext!;
            return StandardErrorHelpers.CreateReadFailure(httpContext, ex, "Related records query execution failed");
        }
    }

    private static bool IsClientSafeInvalidOperation(InvalidOperationException exception)
    {
        if (string.IsNullOrWhiteSpace(exception.Message))
        {
            return false;
        }

        return exception.Message.StartsWith("Invalid related query", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryValidateUnsupportedRelatedRecordsParameters(
        QueryRelatedRecordsParameters queryParams,
        out string? errorMessage)
    {
        var unsupported = new List<string>();

        if (!string.IsNullOrWhiteSpace(queryParams.GdbVersion))
        {
            unsupported.Add("gdbVersion");
        }

        if (!string.IsNullOrWhiteSpace(queryParams.SqlFormat) &&
            !queryParams.SqlFormat.Equals("standard", StringComparison.OrdinalIgnoreCase) &&
            !queryParams.SqlFormat.Equals("native", StringComparison.OrdinalIgnoreCase) &&
            !queryParams.SqlFormat.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            unsupported.Add("sqlFormat");
        }

        if (queryParams.HistoricMoment.HasValue)
        {
            unsupported.Add("historicMoment");
        }

        if (unsupported.Count == 0)
        {
            errorMessage = null;
            return true;
        }

        errorMessage = $"Unsupported query parameters: {string.Join(", ", unsupported)}.";
        return false;
    }

    private static string BuildObjectIdSample(long[] objectIds)
    {
        const int maxSampleCount = 10;
        if (objectIds.Length == 0)
        {
            return string.Empty;
        }

        var sample = string.Join(",", objectIds.Take(maxSampleCount));
        return objectIds.Length > maxSampleCount
            ? $"{sample},..."
            : sample;
    }

    private static int ResolveRelationshipId(MetadataV2Relationship relationship)
        => FeatureServerEndpoints.EffectiveRelationshipId(relationship);

    private readonly record struct RelatedResourceLookup(
        MetadataV2GraphSnapshot Snapshot,
        MetadataV2Service Service,
        MetadataV2Relationship Relationship,
        HttpContext Context)
    {
        public required string Protocol { get; init; }
    }

    private static bool TryResolveRelatedResource(
        RelatedResourceLookup request,
        out MetadataV2Object? resource,
        out MetadataV2Layer? publication,
        out int layerId)
    {
        var (snapshot, service, relationship, httpContext) = request;
        resource = null;
        publication = null;
        layerId = -1;

        if (!snapshot.Index.ResourcesById.TryGetValue(relationship.RelatedResourceId, out resource))
        {
            return false;
        }

        var relatedResourceId = resource.Metadata.Id;
        var relatedResource = resource;
        // The layer that the relationship in the layer description names as relatedTableId.
        publication = snapshot.PublicationsForService(service.Metadata.Id)
            .Where(pub =>
                string.Equals(pub.ResourceId, relatedResourceId, StringComparison.OrdinalIgnoreCase) &&
                snapshot.IsRoutable(pub, request.Protocol) &&
                TenantScopeHelpers.IsPublicationVisible(httpContext, pub, relatedResource, service))
            .OrderByDescending(static pub => pub.IsPrimary)
            .ThenBy(pub => pub.LayerIndex ?? snapshot.ResolveStorageLayerId(relatedResource) ?? -1)
            .FirstOrDefault();
        if (publication is null)
        {
            return false;
        }

        layerId = publication.LayerIndex
            ?? snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource)
            ?? -1;
        return layerId >= 0;
    }

    private static int? ResolveStorageLayerId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
        => snapshot.ResolveStorageLayerId(publication, resource);

    private sealed class SourceGlobalIdLookup
    {
        public required MetadataV2ServiceLayerTriple Layer { get; init; }
        public MetadataV2Field? GlobalIdField { get; init; }
        public required QueryRelatedRecordsParameters QueryParams { get; init; }
    }

    private static (MetadataV2Field? GlobalIdField, IResult? Error) ValidateSourceSelectors(
        HttpContext httpContext,
        MetadataV2Object resource,
        QueryRelatedRecordsParameters queryParams)
    {
        if (queryParams.ObjectIds.Length == 0 && queryParams.GlobalIds is not { Length: > 0 })
        {
            return (null, StandardErrorHelpers.CreateBadRequest(httpContext,
                "Invalid query parameters",
                ["objectIds or globalIds parameter is required"]));
        }

        if (queryParams.GlobalIds is not { Length: > 0 })
        {
            return (null, null);
        }

        var field = FeatureServerGlobalIds.ResolveGlobalIdField(resource);
        if (field is null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(httpContext,
                "globalIds is not supported for this layer",
                ["The target layer does not have a configured globalIdField."]));
        }

        return (field, null);
    }

    // ObjectId is the id the layer publishes; StorageId is null when no visible row carries it.
    private readonly record struct SourceFeature(long ObjectId, long? StorageId);

    [RequiresPublishedLayerScope]
    private async Task<SourceFeature[]> ResolveSourceFeaturesAsync(
        HttpContext httpContext,
        SourceGlobalIdLookup lookup,
        CancellationToken cancellationToken)
    {
        var reader = await LayerFeatureReaders.ResolveAsync(httpContext.RequestServices, lookup.Layer, cancellationToken)
            .ConfigureAwait(false);
        var sources = await ResolveObjectIdSourcesAsync(reader, lookup, cancellationToken).ConfigureAwait(false);
        if (lookup.QueryParams.GlobalIds is not { Length: > 0 } globalIds || lookup.GlobalIdField is null)
        {
            return sources;
        }

        var lookupContext = new GlobalIdLookupContext
        {
            Reader = reader,
            FilterExpressionService = _filterExpressionService,
            Resource = lookup.Layer.Resource,
            Field = lookup.GlobalIdField,
            StorageLayerId = lookup.Layer.StorageLayerId!.Value
        };
        var globalIdSources = await ResolveGlobalIdSourcesAsync(lookupContext, globalIds, cancellationToken).ConfigureAwait(false);
        return [.. sources.Concat(globalIdSources).DistinctBy(static source => source.ObjectId)];
    }

    [RequiresPublishedLayerScope]
    private async Task<SourceFeature[]> ResolveObjectIdSourcesAsync(
        IFeatureReader reader,
        SourceGlobalIdLookup lookup,
        CancellationToken cancellationToken)
    {
        var uniqueObjectIds = lookup.QueryParams.ObjectIds.Distinct().ToArray();
        var storageIds = await GeoServicesFeatureObjectIdResolver.ResolveStorageIdsAsync(
            reader,
            _filterExpressionService,
            lookup.Layer.Resource,
            lookup.Layer.StorageLayerId!.Value,
            uniqueObjectIds,
            cancellationToken).ConfigureAwait(false);
        return [.. uniqueObjectIds
            .Select(objectId => new SourceFeature(
                objectId,
                storageIds.TryGetValue(objectId, out var storageId) ? storageId : null))];
    }

    [RequiresPublishedLayerScope]
    private static async Task<IEnumerable<SourceFeature>> ResolveGlobalIdSourcesAsync(
        GlobalIdLookupContext lookupContext,
        string[] globalIds,
        CancellationToken cancellationToken)
    {
        var matched = await FeatureServerGlobalIds.ResolveFeaturesByGlobalIdsAsync(
            lookupContext,
            globalIds,
            cancellationToken).ConfigureAwait(false);
        return globalIds
            .Where(matched.ContainsKey)
            .Select(globalId => matched[globalId])
            .Select(feature => new SourceFeature(
                FeatureServerGlobalIds.ResolvePublicObjectId(feature, lookupContext.Resource),
                feature.Id))
            .DistinctBy(static source => source.ObjectId);
    }

    private static RelatedRecordGroup[] CountRelatedRecordsBySource(
        SourceFeature[] sources,
        RelatedRecordGroup[] storageGroups)
        => RegroupBySource(sources, storageGroups, static (objectId, group) => new RelatedRecordGroup
        {
            ObjectId = objectId,
            Count = group?.Count ?? 0,
            RelatedRecords = null
        });

    private static RelatedRecordGroup[] ListRelatedRecordsBySource(
        SourceFeature[] sources,
        RelatedRecordGroup[] storageGroups)
        => RegroupBySource(sources, storageGroups, static (objectId, group) => new RelatedRecordGroup
        {
            ObjectId = objectId,
            Count = null,
            RelatedRecords = group?.RelatedRecords ?? []
        });

    private static RelatedRecordGroup[] RegroupBySource(
        SourceFeature[] sources,
        RelatedRecordGroup[] storageGroups,
        Func<long, RelatedRecordGroup?, RelatedRecordGroup> regroup)
    {
        var groupsByStorageId = storageGroups.ToDictionary(static group => group.ObjectId);
        return [.. sources.Select(source => regroup(
            source.ObjectId,
            source.StorageId is { } storageId ? groupsByStorageId.GetValueOrDefault(storageId) : null))];
    }
}
