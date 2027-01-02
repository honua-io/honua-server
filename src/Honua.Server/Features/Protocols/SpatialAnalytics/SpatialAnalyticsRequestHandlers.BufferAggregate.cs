// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Protocols.GeoServices;
using Honua.Infrastructure.Analytics;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Protocols.SpatialAnalytics.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Features.Protocols.SpatialAnalytics;

internal static partial class SpatialAnalyticsRequestHandlers
{
    private const string BufferAggregateOperation = "buffer-aggregate";

    public static async Task<IResult> HandleBufferAggregatePost(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        var logger = context.RequestServices
            .GetService<ILoggerFactory>()?.CreateLogger("Honua.Server.Features.Protocols.SpatialAnalytics.BufferAggregate");
        var editionError = RequireProEdition(context, BufferAggregateOperation, logger);
        if (editionError != null)
        {
            return editionError;
        }

        var cancellationToken = GeoServicesRequestValueHelpers.GetTimeoutAwareCancellationToken(context);

        var (values, readError) = await ReadRequestValuesAsync(context, cancellationToken);
        if (values == null)
        {
            return readError!;
        }

        var (validatedLayerId, resource, publication, resourceError) = await ValidateRestResourceAsync(
            context, serviceId, layerId, cancellationToken);
        if (resourceError != null)
        {
            return resourceError;
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        return await HandleBufferAggregateCoreAsync(
            context,
            values,
            validatedLayerId,
            resource!,
            serviceId,
            HonuaTelemetry.Protocols.FeatureServer,
            logger,
            cancellationToken);
    }

    public static async Task<IResult> HandleOgcBufferAggregatePost(
        string collectionId,
        HttpContext context)
    {
        var logger = context.RequestServices
            .GetService<ILoggerFactory>()?.CreateLogger("Honua.Server.Features.Protocols.SpatialAnalytics.BufferAggregate");
        var editionError = RequireProEdition(context, BufferAggregateOperation, logger);
        if (editionError != null)
        {
            return editionError;
        }

        var cancellationToken = GeoServicesRequestValueHelpers.GetTimeoutAwareCancellationToken(context);

        var (values, readError) = await ReadRequestValuesAsync(context, cancellationToken);
        if (values == null)
        {
            return readError!;
        }

        var (layerId, resource, publication, resourceError) = await ValidateOgcResourceAsync(context, collectionId, cancellationToken);
        if (resourceError != null)
        {
            return resourceError;
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        return await HandleBufferAggregateCoreAsync(
            context,
            values,
            layerId,
            resource!,
            serviceId: null,
            HonuaTelemetry.Protocols.OgcFeatures,
            logger,
            cancellationToken);
    }

    [RequiresPublishedLayerScope]
    private static async Task<IResult> HandleBufferAggregateCoreAsync(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values,
        int layerId,
        MetadataV2Object resource,
        string? serviceId,
        string protocol,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        using var activity = StartAnalyticsActivity(BufferAggregateOperation, protocol, serviceId, layerId);

        if (logger != null)
        {
            SpatialAnalyticsLog.RequestReceived(logger, BufferAggregateOperation, layerId);
        }

        var startTimestamp = TimeProvider.System.GetTimestamp();
        var analyticsLimits = context.RequestServices
            .GetRequiredService<IOptions<LimitsOptions>>().Value.Analytics;

        // distance (required). Parsed as a non-negative number; the per-unit
        // upper bound is enforced after we know the unit so callers cannot
        // bypass MaxBufferDistanceMeters by switching to a larger unit.
        var distanceStr = GetValueString(values, SpatialAnalyticsParameters.BufferDistance);
        if (string.IsNullOrWhiteSpace(distanceStr) ||
            !double.TryParse(distanceStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance) ||
            double.IsNaN(distance) || double.IsInfinity(distance) || distance < BufferAggregateQuery.MinDistanceMeters)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "distance parameter is required",
                [$"distance must be a non-negative number ≥ {BufferAggregateQuery.MinDistanceMeters}."]);
        }

        // unit (default: meters).
        var unitStr = GetValueString(values, SpatialAnalyticsParameters.BufferUnit);
        DistanceUnit unit;
        if (string.IsNullOrWhiteSpace(unitStr))
        {
            unit = DistanceUnit.Meters;
        }
        else
        {
            switch (unitStr.ToLowerInvariant())
            {
                case "meters":
                case "meter":
                case "m":
                    unit = DistanceUnit.Meters;
                    break;
                case "kilometers":
                case "kilometer":
                case "km":
                    unit = DistanceUnit.Kilometers;
                    break;
                case "feet":
                case "foot":
                case "ft":
                    unit = DistanceUnit.Feet;
                    break;
                case "miles":
                case "mile":
                case "mi":
                    unit = DistanceUnit.Miles;
                    break;
                default:
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid unit",
                        ["unit must be one of: meters, kilometers, feet, miles."]);
            }
        }

        // Cap the buffer in meters so non-meter units cannot bypass the limit
        // (e.g. distance=80 unit=miles → ~128.7 km vs a 100 km cap).
        var distanceInMeters = ConvertDistanceToMeters(distance, unit);
        if (distanceInMeters > analyticsLimits.MaxBufferDistanceMeters)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid distance",
                [$"distance must not exceed {analyticsLimits.MaxBufferDistanceMeters} meters (in the supplied unit)."]);
        }

        activity?.SetTag("buffer.distance", distance);
        activity?.SetTag("buffer.distance_meters", distanceInMeters);

        // dissolve (default: true — one dissolved polygon per group).
        var dissolve = true;
        var dissolveStr = GetValueString(values, SpatialAnalyticsParameters.Dissolve);
        if (!string.IsNullOrWhiteSpace(dissolveStr) &&
            !bool.TryParse(dissolveStr, out dissolve))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid dissolve",
                ["dissolve must be 'true' or 'false'."]);
        }

        // groupByFields (optional comma-separated list).
        var visibleResource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken);
        var reservedGroupByNames = dissolve ? ReservedBufferDissolveOutputNames : ReservedBufferPerFeatureOutputNames;
        var (groupByFields, groupByError) = ParseBufferGroupByFields(
            context, new BufferGroupByParseRequest(values, visibleResource, reservedGroupByNames));
        if (groupByError != null)
        {
            return groupByError;
        }

        // outStatistics (optional).
        if (!TryParseOutStatistics(context, values, out var outStatistics, out var outStatsError))
        {
            return outStatsError!;
        }

        // outStatistics require a GROUP BY, which only exists in the dissolve=true
        // SQL path. Allowing dissolve=false + outStatistics would emit aggregate
        // columns without a GROUP BY and produce invalid SQL at execution time.
        if (!dissolve && outStatistics.HasValue && !outStatistics.Value.IsDefaultOrEmpty)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid outStatistics",
                ["outStatistics requires dissolve=true; per-feature buffers cannot carry aggregate statistics."]);
        }

        var outStatsValidationError = ValidateOutStatistics(context, outStatistics, new OutStatisticsValidation
        {
            Resource = visibleResource,
            ReservedOutputNames = ReservedBufferDissolveOutputNames,
            OperationName = BufferAggregateOperation,
            ConflictingOutputNames = groupByFields,
        });
        if (outStatsValidationError != null)
        {
            return outStatsValidationError;
        }

        outStatistics = BindToSchemaFields(visibleResource, outStatistics);

        // Feature query (where + SQL filter + objectIds + spatial + temporal).
        var (featureQuery, filterError) = await AnalyticsFeatureQueryFactory.TryBuildAsync(
            context, values, resource, cancellationToken);
        if (featureQuery == null)
        {
            return filterError!;
        }

        var bufferQuery = new BufferAggregateQuery
        {
            Distance = distance,
            Unit = unit,
            Dissolve = dissolve,
            GroupByFields = groupByFields,
            OutStatistics = outStatistics,
            MaxInputFeatures = analyticsLimits.MaxInputFeatures
        };

        if (!TryGetAnalyticsReader(context, BufferAggregateOperation, logger, out var reader, out var readerError))
        {
            return readerError!;
        }

        ImmutableArray<IReadOnlyDictionary<string, object?>> rows;
        try
        {
            rows = await reader.QueryBufferAggregateAsync(layerId, featureQuery.Value, bufferQuery, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            LogRequestFailed(logger, (BufferAggregateOperation, layerId), ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentional broad catch: this is the request-handling boundary for the buffer-aggregate
        // analytics query; the failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRequestFailed(logger, (BufferAggregateOperation, layerId), ex);
            return CreateReaderFailureResult(context, BufferAggregateOperation, ex);
        }

        // Buffer aggregate is bounded by MaxInputFeatures (no distinct result cap).
        // The dissolve=true path collapses the source set to a small number of
        // groups, so rows.Length cannot be used to detect input truncation; both
        // dissolve modes emit "_inputCount" so the handler reports overflow
        // consistently regardless of dissolve flag.
        var inputCount = ExtractInputCount(ref rows);
        var (inputTruncated, _) = DetectOverflow(
            inputCount, rows.Length, analyticsLimits.MaxInputFeatures, maxOutputRows: null);
        if (inputTruncated && logger != null)
        {
            SpatialAnalyticsLog.InputTruncated(logger, BufferAggregateOperation, layerId, analyticsLimits.MaxInputFeatures);
        }

        rows = TrimOverflowRows(rows, analyticsLimits.MaxInputFeatures, maxOutputRows: null);

        var features = new SpatialAnalyticsFeature[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            features[i] = MapRowToFeature(rows[i]);
        }

        var elapsed = TimeProvider.System.GetElapsedTime(startTimestamp);
        if (logger != null)
        {
            SpatialAnalyticsLog.RequestCompleted(
                logger, BufferAggregateOperation, layerId, features.Length, elapsed.TotalMilliseconds);
        }

        var response = new SpatialAnalyticsFeatureCollection
        {
            Features = features,
            NumberReturned = features.Length,
            Metadata = new SpatialAnalyticsMetadata
            {
                Operation = BufferAggregateOperation,
                InputTruncated = inputTruncated,
                ResultTruncated = false,
                MaxInputFeatures = analyticsLimits.MaxInputFeatures,
                MaxOutputRows = null
            }
        };

        return WriteAnalyticsResponse(response);
    }

    private readonly record struct BufferGroupByParseRequest(
        IReadOnlyDictionary<string, StringValues> Values,
        MetadataV2Object Resource,
        FrozenSet<string> ReservedOutputNames);

    private static (ImmutableArray<string>? Fields, IResult? Error) ParseBufferGroupByFields(
        HttpContext context,
        BufferGroupByParseRequest request)
    {
        var groupByStr = GetValueString(request.Values, SpatialAnalyticsParameters.GroupByFields);
        if (string.IsNullOrWhiteSpace(groupByStr))
        {
            return (null, null);
        }

        var parsed = groupByStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parsed.Length == 0)
        {
            return (null, null);
        }

        var error = ValidateSchemaFields(context, new SchemaFieldListValidation
        {
            ParameterName = "groupByFields",
            Fields = parsed,
            Resource = request.Resource,
            ReservedOutputNames = request.ReservedOutputNames,
            OperationName = BufferAggregateOperation,
        });
        return error is not null ? (null, error) : (BindToSchemaFields(request.Resource, parsed), null);
    }

    private static double ConvertDistanceToMeters(double distance, DistanceUnit unit) =>
        DistanceConversions.ToMeters(distance, unit);
}
