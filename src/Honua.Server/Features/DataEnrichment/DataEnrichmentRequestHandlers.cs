// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
#if HONUA_EXCLUDE_GEOSERVICES
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
#else
using Honua.Infrastructure.Analytics;
#endif
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.DataEnrichment.Models;
using Honua.Server.Features.Protocols.SpatialAnalytics.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Features.DataEnrichment;

internal static class DataEnrichmentRequestHandlers
{
    private const string LoggerCategory = "Honua.Server.Features.DataEnrichment";
    private const string ProtocolName = "DataEnrichment";

    // Enrichment compute is a curated facade over spatial join, so every enrichment route shares
    // the spatial-join entitlement rather than introducing a separate SKU line.
    private const string EnrichmentEntitlementKey = "analytics.spatial-join";

    internal static IResult? RequireEnrichmentEntitlement(HttpContext context)
        => LicenseGate.RequireEntitlement(
            context,
            EnrichmentEntitlementKey,
            "Data enrichment",
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory));

    public static IResult HandleCatalogGet(HttpContext context)
    {
        if (RequireEnrichmentEntitlement(context) is { } editionError)
        {
            return editionError;
        }

        var catalog = context.RequestServices.GetRequiredService<EnrichmentCatalog>();

        var descriptors = catalog.Datasets
            .Select(d => new EnrichmentDatasetDescriptor
            {
                Key = d.Key,
                DisplayName = d.DisplayName,
                Category = d.Category,
                DefaultPredicate = string.IsNullOrWhiteSpace(d.Predicate) ? "intersects" : d.Predicate,
                Attributes = d.Attributes.ToArray()
            })
            .ToArray();

        var response = new EnrichmentCatalogResponse { Datasets = descriptors };
        return Results.Json(response, EnrichmentJsonContext.Default.EnrichmentCatalogResponse);
    }

    public static async Task<IResult> HandleDatasetsGet(HttpContext context)
    {
        if (RequireEnrichmentEntitlement(context) is { } editionError)
        {
            return editionError;
        }

        var catalog = context.RequestServices.GetRequiredService<EnrichmentDatasetCatalogService>();
        var edition = ResolveEdition(context);

        var datasets = await catalog.ListMetadataAsync(edition, context.RequestAborted).ConfigureAwait(false);
        var response = new EnrichmentDatasetsResponse { Datasets = datasets.ToArray() };
        return Results.Json(response, EnrichmentJsonContext.Default.EnrichmentDatasetsResponse);
    }

    public static async Task<IResult> HandleDatasetGet(string id, HttpContext context)
    {
        if (RequireEnrichmentEntitlement(context) is { } editionError)
        {
            return editionError;
        }

        var catalog = context.RequestServices.GetRequiredService<EnrichmentDatasetCatalogService>();
        var edition = ResolveEdition(context);

        var dataset = await catalog.GetMetadataAsync(id, edition, context.RequestAborted).ConfigureAwait(false);
        if (dataset is null)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                "Unknown enrichment dataset",
                [$"No enrichment dataset is registered with id '{id}' for your edition."]);
        }

        return Results.Json(dataset, EnrichmentJsonContext.Default.EnrichmentDatasetMetadata);
    }

    public static async Task<IResult> HandleEnrichPost(HttpContext context)
    {
        if (RequireEnrichmentEntitlement(context) is { } editionError)
        {
            return editionError;
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);

        var cancellationToken = context.RequestAborted;

        EnrichmentRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(
                EnrichmentJsonContext.Default.EnrichmentRequest, cancellationToken);
        }
        catch (JsonException)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Invalid request body", ["The request body must be a JSON object."]);
        }

        if (request is null)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Invalid request body", ["A JSON request body is required."]);
        }

        // Inline GeoJSON source is deferred to the async/managed batch path: the only
        // inline spatial-join engine (analytics.spatial-join-managed) is job-dispatched.
        if (request.Features is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Inline GeoJSON source not supported",
                ["Inline GeoJSON enrichment is not available on the synchronous endpoint. "
                    + "Use a registered sourceLayerId, or submit an async batch enrichment job via the "
                    + "'enrichment.enrich' process (POST /ogc/processes/processes/enrichment.enrich/execution), which "
                    + "accepts a staged FeatureCollection through its 'input' data URI."]);
        }

        // ----- Resolve the enrichment dataset from the managed/config catalog -----
        var catalog = context.RequestServices.GetRequiredService<EnrichmentDatasetCatalogService>();
        var idOrKey = !string.IsNullOrWhiteSpace(request.DatasetId) ? request.DatasetId : request.DatasetKey;
        var dataset = await catalog.ResolveAsync(idOrKey, cancellationToken).ConfigureAwait(false);
        if (dataset is null)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                "Unknown enrichment dataset",
                [string.IsNullOrWhiteSpace(idOrKey)
                    ? "datasetId is required."
                    : $"No enrichment dataset is registered with id '{idOrKey}'."]);
        }

        // ----- Enforce the dataset's minimum edition tier -----
        var callerEdition = ResolveEdition(context);
        if (callerEdition < dataset.MinimumEdition)
        {
            return StandardErrorHelpers.CreatePaymentRequired(
                context,
                $"Enrichment dataset '{dataset.Id}' requires the {dataset.MinimumEdition} edition.",
                [$"Current edition is {callerEdition}."]);
        }

        if (request.SourceLayerId is not { } sourceLayerId || sourceLayerId < 0)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Invalid sourceLayerId", ["sourceLayerId must be a non-negative layer identifier."]);
        }

        if (sourceLayerId == dataset.LayerId)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid sourceLayerId",
                ["sourceLayerId must differ from the enrichment dataset's layer."]);
        }

        // ----- Resolve the effective predicate (method → predicate → default) -----
        if (!TryResolvePredicate(request, dataset, out var predicate, out var predicateError))
        {
            return predicateError!.Status == StatusCodes.Status501NotImplemented
                ? StandardErrorHelpers.CreateNotImplemented(context, predicateError.Title, predicateError.Details)
                : StandardErrorHelpers.CreateBadRequest(context, predicateError.Title, predicateError.Details);
        }

        var analyticsLimits = context.RequestServices
            .GetRequiredService<IOptions<LimitsOptions>>().Value.Analytics;

        // ----- Resolve the dwithin distance (caller override → dataset default) -----
        double? distanceMeters = request.DistanceMeters ?? dataset.DistanceMeters;
        if (predicate == SpatialJoinPredicate.DWithin)
        {
            if (distanceMeters is not { } distance || double.IsNaN(distance) || double.IsInfinity(distance) || distance <= 0d)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "distance is required",
                    ["distanceMeters (a positive number) is required for the within-distance method."]);
            }

            if (distance > analyticsLimits.MaxDWithinDistanceMeters)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Invalid distance",
                    [$"distanceMeters must not exceed {analyticsLimits.MaxDWithinDistanceMeters} meters."]);
            }
        }
        else
        {
            distanceMeters = null;
        }

        // ----- Resolve aggregates (count/sum/avg/min/max) -----
        if (!TryBuildStatistics(request.Aggregates, out var outStatistics, out var statsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid aggregates", [statsError!]);
        }

        // ----- Resolve and authorize the source layer (read access) -----
        var sourceValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, sourceLayerId, scope: AccessScope.Read, requiredProtocol: null, cancellationToken: cancellationToken);
        if (!sourceValidation.IsValid)
        {
            return sourceValidation.ErrorResult!;
        }

        // ----- Resolve and authorize the enrichment (join) layer (read access) -----
        var datasetValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context, dataset.LayerId, scope: AccessScope.Read, requiredProtocol: null, cancellationToken: cancellationToken);
        if (!datasetValidation.IsValid)
        {
            return datasetValidation.ErrorResult!;
        }

        // The rows must come from the layers that passed the access check. The requested number can also be the storage
        // id of another layer, one that is not served.
        if (ResolveValidatedStorageLayerId(sourceValidation) is not { } sourceStorageLayerId
            || ResolveValidatedStorageLayerId(datasetValidation) is not { } datasetStorageLayerId)
        {
            return StandardErrorHelpers.CreateNotFound(context, "The requested layers are not available for data enrichment.");
        }

        var (carryFields, fieldVisibilityError) = await ResolveEnrichmentFieldsAsync(
            context,
            new EnrichmentFieldSelection
            {
                Request = request,
                Dataset = dataset,
                DatasetResource = datasetValidation.Resource!,
                OutStatistics = outStatistics,
            },
            cancellationToken);
        if (fieldVisibilityError is not null)
        {
            return fieldVisibilityError;
        }

#if HONUA_EXCLUDE_GEOSERVICES
        outStatistics = ApplyStatisticFieldTypes(outStatistics, datasetValidation.Resource!);
#else
        outStatistics = AnalyticsFeatureQueryFactory.ApplyStatisticFieldTypes(outStatistics, datasetValidation.Resource!);
#endif

        var joinLayerSrid = datasetValidation.Resource!.ReadSrid() ?? SpatialReference.WGS84.ToSrid();

        // ----- Build the source-layer FeatureQuery (where filter only) -----
#if HONUA_EXCLUDE_GEOSERVICES
        var (featureQuery, filterError) = BuildWhereOnlyFeatureQuery(
            context, sourceValidation.Resource!, request.Where);
#else
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.Where))
        {
            values[SpatialAnalyticsParameters.Where] = request.Where;
        }

        var (featureQuery, filterError) = await AnalyticsFeatureQueryFactory.TryBuildAsync(
            context, values, sourceValidation.Resource!, cancellationToken);
#endif
        if (featureQuery is null)
        {
            return filterError!;
        }

        var joinQuery = new SpatialJoinQuery
        {
            JoinLayerId = datasetStorageLayerId,
            JoinPublication = datasetValidation.Publication,
            JoinLayerSrid = joinLayerSrid,
            Predicate = predicate,
            DistanceMeters = distanceMeters,
            CarryFields = carryFields,
            OutStatistics = outStatistics,
            MaxInputFeatures = analyticsLimits.MaxInputFeatures
        };

        using var activity = StartEnrichActivity(dataset.Id, predicate, sourceLayerId);

        var reader = context.RequestServices.GetService<ISpatialAnalyticsReader>();
        if (reader is null)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Spatial analytics backend not available",
                ["Data enrichment is not supported by the active feature-store provider."]);
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(sourceValidation.Publication);
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows;
        try
        {
            rows = await reader.QuerySpatialJoinAsync(sourceStorageLayerId, featureQuery.Value, joinQuery, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            return RecordAndMapEnrichFailure(new(context, activity, logger), new(dataset.Id, sourceLayerId), ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: this is the enrichment
            // reader call boundary; the failure is logged and mapped to a safe error
            // response below.
            return RecordAndMapEnrichFailure(new(context, activity, logger), new(dataset.Id, sourceLayerId), ex);
        }

        // ----- Over-limit guard: point large inputs at the async batch path -----
        if (rows.Length > analyticsLimits.MaxInputFeatures)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(
                context,
                "Enrichment input too large for the synchronous endpoint",
                [$"The source selection exceeds the synchronous enrichment limit of {analyticsLimits.MaxInputFeatures} features. "
                    + "Submit an async batch enrichment job via the 'enrichment.enrich' process "
                    + "(POST /ogc/processes/processes/enrichment.enrich/execution) for larger inputs; poll status and fetch "
                    + "results through /ogc/processes/jobs/{jobId}."]);
        }

        var features = new SpatialAnalyticsFeature[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            features[i] = MapRowToFeature(rows[i]);
        }

        activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, features.Length);

        var response = new SpatialAnalyticsFeatureCollection
        {
            Features = features,
            NumberReturned = features.Length,
            Metadata = new SpatialAnalyticsMetadata
            {
                Operation = "enrich",
                InputTruncated = false,
                ResultTruncated = false,
                MaxInputFeatures = analyticsLimits.MaxInputFeatures,
                MaxOutputRows = null
            }
        };

        // Echo the dataset attribution so downstream consumers can comply with the
        // provider's terms.
        if (!string.IsNullOrWhiteSpace(dataset.Attribution))
        {
            context.Response.Headers["X-Honua-Data-Attribution"] = dataset.Attribution;
        }

        return Results.Json(
            response,
            SpatialAnalyticsJsonContext.Default.SpatialAnalyticsFeatureCollection,
            contentType: "application/geo+json");
    }

    private static int? ResolveValidatedStorageLayerId(LayerValidationHelpers.MetadataV2ValidationResult validation)
        => validation is { Snapshot: { } snapshot, Publication: { } publication }
            ? snapshot.ResolveStorageLayerId(publication, validation.Resource)
            : null;

    private readonly record struct EnrichFailureContext(HttpContext Context, Activity? Activity, ILogger? Logger);

    private readonly record struct EnrichTarget(string DatasetId, int SourceLayerId);

    private static IResult RecordAndMapEnrichFailure(EnrichFailureContext failure, EnrichTarget target, Exception ex)
    {
        HonuaTelemetry.RecordException(failure.Activity, ex);
        if (failure.Logger is not null)
        {
            LogEnrichFailed(failure.Logger, target.DatasetId, target.SourceLayerId, ex);
        }

        return MapEnrichmentExecutionFailure(failure.Context, ex);
    }

    internal static IResult MapEnrichmentExecutionFailure(HttpContext context, Exception ex)
    {
        if (ex is NotSupportedException)
        {
            var reason = ErrorMessageSanitizer.Sanitize(ex.Message, "Data enrichment is not supported for this layer.");
            return StandardErrorHelpers.CreateNotImplemented(context, "Data enrichment is not supported for this layer", [reason]);
        }

        if (ex is ArgumentException)
        {
            var sanitized = ErrorMessageSanitizer.Sanitize(ex.Message, "Invalid data enrichment request.");
            return StandardErrorHelpers.CreateBadRequest(context, "Data enrichment failed", [sanitized]);
        }

        if (ExceptionMapper.IsRetryableServiceUnavailable(ex)
            || ex is TimeoutException
                or Honua.Core.Exceptions.MaskedFieldReferenceException
                or Honua.Core.Exceptions.ResourceAccessDeniedException)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }

        return StandardErrorHelpers.CreateInternalServerError(context, "Data enrichment request failed.");
    }

    private static HonuaEdition ResolveEdition(HttpContext context)
    {
        var status = context.RequestServices.GetService<ILicenseStatusProvider>()?.GetCurrentStatus();
        return status?.Edition ?? HonuaEdition.Community;
    }

    private static Activity? StartEnrichActivity(string datasetId, SpatialJoinPredicate predicate, int sourceLayerId)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity("honua.enrich.enrich");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, ProtocolName);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "enrich");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, sourceLayerId);
        activity?.SetTag("honua.enrich.dataset", datasetId);
        activity?.SetTag("honua.enrich.method", predicate.ToString());
        return activity;
    }

    // Resolves the effective spatial predicate from the enrichment method vocabulary,
    // a direct predicate override, or the dataset default.
    //
    // The enrichment vocabulary is DATASET-SUBJECT: the caller
    // asks what the enrichment dataset does to the source features being enriched,
    // so `point-in-polygon`/`contains` means "the dataset polygon contains my source
    // feature" (canonical JoinContainsTarget — the dataset layer is the join side)
    // and `within` means "the dataset feature sits inside my source feature"
    // (canonical TargetContainsJoin). Mapping `contains` onto the target-subject
    // direction is what made synchronous point-in-polygon evaluate
    // ST_Contains(point, polygon) and always return zero matches.
    private static bool TryResolvePredicate(
        EnrichmentRequest request,
        ResolvedEnrichmentDataset dataset,
        out SpatialJoinPredicate predicate,
        out EnrichmentError? error)
    {
        predicate = SpatialJoinPredicate.Intersects;
        error = null;

        if (!string.IsNullOrWhiteSpace(request.Method))
        {
            switch (request.Method.Trim().ToLowerInvariant())
            {
                case "intersects":
                    predicate = SpatialJoinPredicate.Intersects;
                    return true;
                case "point-in-polygon" or "point_in_polygon" or "pip" or "contains":
                    predicate = SpatialJoinPredicate.JoinContainsTarget;
                    return true;
                case "within":
                    predicate = SpatialJoinPredicate.TargetContainsJoin;
                    return true;
                case "within-distance" or "within_distance" or "dwithin":
                    predicate = SpatialJoinPredicate.DWithin;
                    return true;
                case "nearest-neighbor" or "nearest_neighbor" or "nearest":
                    error = new EnrichmentError(
                        StatusCodes.Status501NotImplemented,
                        "Method not supported",
                        ["The nearest-neighbor method is not available on the synchronous layer-backed endpoint. "
                            + "Submit an async batch enrichment job via the 'enrichment.enrich' process "
                            + "(POST /ogc/processes/processes/enrichment.enrich/execution) with method=nearest-neighbor."]);
                    return false;
                default:
                    error = new EnrichmentError(
                        StatusCodes.Status400BadRequest,
                        "Invalid method",
                        ["method must be one of: intersects, point-in-polygon, within, within-distance, nearest-neighbor."]);
                    return false;
            }
        }

        var predicateStr = string.IsNullOrWhiteSpace(request.Predicate) ? dataset.DefaultPredicate : request.Predicate;
        switch (predicateStr?.Trim().ToLowerInvariant())
        {
            case null or "" or "intersects":
                predicate = SpatialJoinPredicate.Intersects;
                return true;
            case "contains":
                predicate = SpatialJoinPredicate.JoinContainsTarget;
                return true;
            case "within":
                predicate = SpatialJoinPredicate.TargetContainsJoin;
                return true;
            case "dwithin":
                predicate = SpatialJoinPredicate.DWithin;
                return true;
            default:
                error = new EnrichmentError(
                    StatusCodes.Status400BadRequest,
                    "Invalid predicate",
                    ["predicate must be one of: intersects, contains, within, dwithin."]);
                return false;
        }
    }

    // Maps the enrichment aggregate vocabulary (count/sum/avg/min/max) onto the
    // canonical statistic definitions consumed by the spatial-join pipeline.
    internal static bool TryBuildStatistics(
        EnrichmentAggregate[]? aggregates,
        out ImmutableArray<StatisticDefinition>? outStatistics,
        out string? error)
    {
        outStatistics = null;
        error = null;

        if (aggregates is not { Length: > 0 })
        {
            return true;
        }

        var builder = ImmutableArray.CreateBuilder<StatisticDefinition>(aggregates.Length);
        foreach (var aggregate in aggregates)
        {
            if (aggregate is null)
            {
                error = "Aggregate entries cannot be null.";
                return false;
            }

            if (!TryParseStatisticType(aggregate.StatisticType, out var statisticType))
            {
                error = "statisticType must be one of: count, sum, avg, min, max.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(aggregate.OnField))
            {
                error = "onField is required for each aggregate.";
                return false;
            }

            var onField = aggregate.OnField.Trim();
            var outName = string.IsNullOrWhiteSpace(aggregate.OutName)
                ? $"{statisticType.ToString().ToLowerInvariant()}_{onField}"
                : aggregate.OutName.Trim();

            builder.Add(new StatisticDefinition
            {
                StatisticType = statisticType,
                OnStatisticField = onField,
                OutStatisticFieldName = outName
            });
        }

        outStatistics = builder.ToImmutable();
        return true;
    }

#if HONUA_EXCLUDE_GEOSERVICES
    private static ImmutableArray<StatisticDefinition>? ApplyStatisticFieldTypes(
        ImmutableArray<StatisticDefinition>? outStatistics,
        MetadataV2Object resource)
    {
        if (!outStatistics.HasValue || outStatistics.Value.IsDefaultOrEmpty)
        {
            return outStatistics;
        }

        var builder = ImmutableArray.CreateBuilder<StatisticDefinition>(outStatistics.Value.Length);
        foreach (var statistic in outStatistics.Value)
        {
            MetadataV2FieldType? resolvedType = null;
            if (!resource.IsHiddenSchemaField(statistic.OnStatisticField))
            {
                var objectIdField = resource.FindPrimaryIdField();
                if (string.Equals(statistic.OnStatisticField, objectIdField?.Name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(statistic.OnStatisticField, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedType = objectIdField?.Type ?? MetadataV2FieldType.Integer;
                }
                else
                {
                    resolvedType = resource.VisibleSchemaFields()
                        .FirstOrDefault(field => string.Equals(field.Name, statistic.OnStatisticField, StringComparison.OrdinalIgnoreCase))
                        ?.Type;
                }
            }

            builder.Add(statistic with { FieldType = resolvedType ?? statistic.FieldType });
        }

        return builder.ToImmutable();
    }
#endif

    private static bool TryParseStatisticType(string? value, out StatisticType statisticType)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "count":
                statisticType = StatisticType.Count;
                return true;
            case "sum":
                statisticType = StatisticType.Sum;
                return true;
            case "avg" or "mean" or "average":
                statisticType = StatisticType.Avg;
                return true;
            case "min":
                statisticType = StatisticType.Min;
                return true;
            case "max":
                statisticType = StatisticType.Max;
                return true;
            default:
                statisticType = StatisticType.Count;
                return false;
        }
    }

    // Shapes an enrichment row into a GeoJSON feature: extracts the source geometry
    // column and leaves the remaining columns (matchCount, carried attributes,
    // aggregates) as feature properties.
    private static SpatialAnalyticsFeature MapRowToFeature(IReadOnlyDictionary<string, object?> row)
    {
        var properties = new Dictionary<string, object?>(row);
        SpatialAnalyticsGeometry? geometry = null;

        if (TryExtractGeometry(properties, "geometry", out var extracted))
        {
            geometry = extracted;
        }

        return new SpatialAnalyticsFeature
        {
            Geometry = geometry,
            Properties = properties
        };
    }

    private static bool TryExtractGeometry(
        Dictionary<string, object?> properties, string key, out SpatialAnalyticsGeometry? geometry)
    {
        geometry = null;
        if (!properties.TryGetValue(key, out var raw) || raw is not string geoJsonStr)
        {
            return false;
        }

        properties.Remove(key);

        try
        {
            using var doc = JsonDocument.Parse(geoJsonStr);
            var root = doc.RootElement;
            var geoType = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString() ?? "Point"
                : "Point";

            var coordsJson = root.TryGetProperty("coordinates", out var coords) ? coords.GetRawText() : null;

            geometry = new SpatialAnalyticsGeometry
            {
                Type = geoType,
                CoordinatesJson = coordsJson
            };
            return true;
        }
        catch (JsonException)
        {
            properties[key] = geoJsonStr;
            geometry = null;
            return false;
        }
    }

    private static readonly Action<ILogger, string, int, Exception?> _enrichFailed =
        LoggerMessage.Define<string, int>(
            LogLevel.Warning,
            new EventId(1, "EnrichFailed"),
            "Data enrichment failed for dataset {DatasetId} on source layer {SourceLayerId}");

    private static void LogEnrichFailed(ILogger logger, string datasetId, int sourceLayerId, Exception ex)
        => _enrichFailed(logger, datasetId, sourceLayerId, ex);

    private static async Task<(ImmutableArray<string>? CarryFields, IResult? Error)> ResolveEnrichmentFieldsAsync(
        HttpContext context,
        EnrichmentFieldSelection selection,
        CancellationToken cancellationToken)
    {
        var visibleDataset = await CallerVisibleSchema
            .HideMaskedFieldsAsync(context, selection.DatasetResource, cancellationToken)
            .ConfigureAwait(false);
        var error = ValidateVisibleFields(context, visibleDataset, ("outputFields", selection.Request.OutputFields))
            ?? ValidateVisibleFields(context, visibleDataset, ("attributes", selection.Request.Attributes))
            ?? ValidateVisibleStatistics(context, visibleDataset, selection.OutStatistics);
        if (error is not null)
        {
            return (null, error);
        }

        var selected = selection.Request.OutputFields is { Length: > 0 }
            ? selection.Request.OutputFields
            : selection.Request.Attributes is { Length: > 0 }
                ? selection.Request.Attributes
                : selection.Dataset.Attributes
                    .Where(field => !visibleDataset.IsHiddenSchemaField(field))
                    .ToArray();
        return (selected.Length > 0 ? [.. selected] : null, null);
    }

    private static IResult? ValidateVisibleFields(
        HttpContext context,
        MetadataV2Object visibleResource,
        (string ParameterName, string[]? Fields) check)
    {
        if (check.Fields is not { Length: > 0 })
        {
            return null;
        }

        foreach (var field in check.Fields)
        {
            if (visibleResource.IsHiddenSchemaField(field))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Invalid {check.ParameterName}",
                    [$"Unknown field '{field}' in {check.ParameterName}."]);
            }
        }

        return null;
    }

    private static IResult? ValidateVisibleStatistics(
        HttpContext context,
        MetadataV2Object visibleResource,
        ImmutableArray<StatisticDefinition>? outStatistics)
    {
        if (!outStatistics.HasValue || outStatistics.Value.IsDefaultOrEmpty)
        {
            return null;
        }

        foreach (var statistic in outStatistics.Value)
        {
            if (visibleResource.IsHiddenSchemaField(statistic.OnStatisticField))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Invalid aggregates",
                    [$"Unknown field '{statistic.OnStatisticField}' in aggregates."]);
            }
        }

        return null;
    }

    private sealed record EnrichmentFieldSelection
    {
        public required EnrichmentRequest Request { get; init; }

        public required ResolvedEnrichmentDataset Dataset { get; init; }

        public required MetadataV2Object DatasetResource { get; init; }

        public ImmutableArray<StatisticDefinition>? OutStatistics { get; init; }
    }

    private sealed record EnrichmentError(int Status, string Title, IReadOnlyList<string> Details);

#if HONUA_EXCLUDE_GEOSERVICES
    private static (FeatureQuery? Query, IResult? Error) BuildWhereOnlyFeatureQuery(
        HttpContext context, MetadataV2Object resource, string? where)
    {
        var srid = resource.ReadSrid() ?? SpatialReference.WGS84.ToSrid();
        if (string.IsNullOrWhiteSpace(where))
        {
            return (new FeatureQuery { SpatialReferenceSrid = srid }, null);
        }

        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var parseResult = filterService.Parse(FilterLanguage.GeoServicesSql, where);
        if (!parseResult.IsSuccess || parseResult.Expression is null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                ErrorMessages.Validation.InvalidParameter,
                [parseResult.ErrorMessage ?? "Invalid filter syntax."]));
        }

        var translation = filterService.Translate(parseResult.Expression, resource);
        if (!translation.IsSuccess)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                ErrorMessages.Validation.InvalidParameter,
                [translation.ErrorMessage ?? "Invalid filter syntax."]));
        }

        return (new FeatureQuery
        {
            Where = where,
            SqlFilter = translation.SqlFilter,
            SpatialReferenceSrid = srid,
        }, null);
    }
#endif
}
