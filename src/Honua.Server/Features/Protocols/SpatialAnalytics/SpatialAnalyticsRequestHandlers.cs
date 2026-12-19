// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.SpatialAnalytics.Abstractions;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Serialization;
using Honua.Protocols.GeoServices;
using Honua.Infrastructure.Analytics;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.Protocols.SpatialAnalytics.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Features.Protocols.SpatialAnalytics;

internal static partial class SpatialAnalyticsRequestHandlers
{
    private const string FeatureServerProtocolName = "FeatureServer";
    private const string OgcFeaturesProtocolName = "OgcFeatures";

    private static readonly FrozenSet<string> EmptyQueryParameters =
        Array.Empty<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static IResult? RequireProEdition(HttpContext context, string operation, ILogger? logger)
    {
        return LicenseGate.RequireEntitlement(
            context,
            ResolveEntitlementKey(operation),
            $"Spatial analytics ({operation})",
            logger);
    }

    private static string ResolveEntitlementKey(string operation) => operation switch
    {
        "cluster" => "analytics.clustering",
        "spatial-join" => "analytics.spatial-join",
        "buffer-aggregate" => "analytics.buffer-aggregate",
        "density" => "analytics.density",
        _ => "analytics.clustering"
    };

    internal static bool TryGetAnalyticsReader(
        HttpContext context,
        string operation,
        ILogger? logger,
        out ISpatialAnalyticsReader reader,
        out IResult? errorResult)
    {
        var resolved = context.RequestServices.GetService<ISpatialAnalyticsReader>();
        if (resolved == null)
        {
            if (logger != null)
            {
                SpatialAnalyticsLog.ReaderUnavailable(logger, operation);
            }

            reader = null!;
            errorResult = StandardErrorHelpers.CreateNotImplemented(
                context,
                "Spatial analytics backend not available",
                [$"Spatial analytics ({operation}) is not supported by the active feature-store provider."]);
            return false;
        }

        reader = resolved;
        errorResult = null;
        return true;
    }

    private static bool TryParseOutStatistics(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values,
        out ImmutableArray<StatisticDefinition>? outStatistics,
        out IResult? errorResult)
    {
        outStatistics = null;
        errorResult = null;

        var outStatsJson = GetValueString(values, SpatialAnalyticsParameters.OutStatistics);
        if (string.IsNullOrWhiteSpace(outStatsJson))
        {
            return true;
        }

        if (!outStatsJson.TrimStart().StartsWith('['))
        {
            outStatsJson = $"[{outStatsJson}]";
        }

        if (!TryParseOutStatisticsJson(outStatsJson, out var parsed, out var statsError))
        {
            errorResult = StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics parameter",
                [statsError ?? "outStatistics must be valid JSON."]);
            return false;
        }

        outStatistics = parsed;
        return true;
    }

    private static bool TryParseOutStatisticsJson(
        string json, out ImmutableArray<StatisticDefinition> outStats, out string? error)
    {
        outStats = ImmutableArray<StatisticDefinition>.Empty;
        error = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Array)
            {
                error = "outStatistics must be a JSON array.";
                return false;
            }

            var builder = ImmutableArray.CreateBuilder<StatisticDefinition>();
            foreach (var element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    error = "Each outStatistics entry must be a JSON object.";
                    return false;
                }

                // Fields must be JSON strings — JsonElement.GetString() throws
                // InvalidOperationException for numeric/boolean/object tokens,
                // so syntactically valid JSON with the wrong value kind would
                // otherwise surface as a 500 instead of a 400.
                var statTypeProp = JsonElementHelpers.ReadStringProperty(element, "statisticType");
                var onFieldProp = JsonElementHelpers.ReadStringProperty(element, "onStatisticField");
                var outFieldProp = JsonElementHelpers.ReadStringProperty(element, "outStatisticFieldName");
                var (statisticType, onField, outFieldName) = (statTypeProp.Value, onFieldProp.Value, outFieldProp.Value);
                if (!statTypeProp.IsValid || !onFieldProp.IsValid || !outFieldProp.IsValid)
                {
                    error = "Each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(statisticType) ||
                    string.IsNullOrWhiteSpace(onField) ||
                    string.IsNullOrWhiteSpace(outFieldName))
                {
                    error = "Each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName.";
                    return false;
                }

                if (!IsValidAnalyticsFieldName(onField!) || !IsValidAnalyticsFieldName(outFieldName!))
                {
                    error = "Each outStatistics field name must be a valid identifier.";
                    return false;
                }

                if (StatisticTypeParser.TryParse(statisticType) is not { } parsedType)
                {
                    error = $"Unsupported statisticType: {LogValueRedactor.SanitizeForLog(statisticType, 64)}.";
                    return false;
                }

                builder.Add(new StatisticDefinition
                {
                    StatisticType = parsedType,
                    OnStatisticField = onField,
                    OutStatisticFieldName = outFieldName
                });
            }

            outStats = builder.ToImmutable();
            return true;
        }
        catch (JsonException)
        {
            error = "outStatistics is not valid JSON.";
            return false;
        }
    }

    private static string? GetValueString(IReadOnlyDictionary<string, StringValues> values, string key)
        => values.TryGetValue(key, out var raw) ? raw.ToString() : null;

    private static async Task<(IReadOnlyDictionary<string, StringValues>? Values, IResult? Error)> ReadRequestValuesAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        if (context.Request.Method == HttpMethods.Post)
        {
            var (values, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(
                context.Request, cancellationToken);
            if (values == null)
            {
                if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return (null, GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType));
                }

                return (null, StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Invalid request body",
                    [readError ?? "Invalid request body."]));
            }

            return (values, null);
        }

        var query = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return (query, null);
    }

    private static SpatialAnalyticsFeature MapRowToFeature(IReadOnlyDictionary<string, object?> row)
    {
        var properties = new Dictionary<string, object?>(row);
        SpatialAnalyticsGeometry? geometry = null;

        // Cluster-hull mode → clusterGeometry, buffer mode → bufferGeometry,
        // density mode → cellGeometry, per-feature cluster / spatial-join → geometry.
        if (TryExtractGeoJsonGeometry(properties, "geometry", out var extracted) ||
            TryExtractGeoJsonGeometry(properties, "clusterGeometry", out extracted) ||
            TryExtractGeoJsonGeometry(properties, "bufferGeometry", out extracted) ||
            TryExtractGeoJsonGeometry(properties, "cellGeometry", out extracted))
        {
            geometry = extracted;
        }

        return new SpatialAnalyticsFeature
        {
            Geometry = geometry,
            Properties = properties
        };
    }

    internal static bool TryExtractGeoJsonGeometry(
        Dictionary<string, object?> properties,
        string key,
        out SpatialAnalyticsGeometry? geometry)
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

            string? coordsJson = root.TryGetProperty("coordinates", out var coords)
                ? coords.GetRawText()
                : null;

            string? geometriesJson = root.TryGetProperty("geometries", out var geometries)
                ? geometries.GetRawText()
                : null;

            geometry = new SpatialAnalyticsGeometry
            {
                Type = geoType,
                CoordinatesJson = coordsJson,
                GeometriesJson = geometriesJson
            };
            return true;
        }
        catch (JsonException)
        {
            // Restore so the raw GeoJSON string is surfaced as a property if parsing failed
            properties[key] = geoJsonStr;
            geometry = null;
            return false;
        }
    }

    private static IResult WriteAnalyticsResponse(SpatialAnalyticsFeatureCollection featureCollection)
    {
        return Results.Json(
            featureCollection,
            SpatialAnalyticsJsonContext.Default.SpatialAnalyticsFeatureCollection,
            contentType: "application/geo+json");
    }

    private static async Task<(int LayerId, MetadataV2Object? Resource, MetadataV2Service? Service, IResult? Error)> ValidateRestResourceAsync(
        HttpContext context, string serviceId, int layerId, CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var resourceResult = await resourceValidator.ValidateServiceLayerV2Async(serviceId, layerId, cancellationToken);
        if (!resourceResult.IsValid)
        {
            return (0, null, null, CreateResourceLookupError(context, resourceResult));
        }

        var triple = resourceResult.Resource;
        if (!IsProtocolEnabled(triple.Service, FeatureServerProtocolName))
        {
            return (0, null, null, StandardErrorHelpers.CreateNotFound(
                context,
                $"{FeatureServerProtocolName} is not enabled for this service."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, triple.Resource, AuthorizationOperation.Query, triple.Service, cancellationToken);
        if (accessError != null)
        {
            return (0, null, null, accessError);
        }

        var storageLayerId = ResolveRestStorageLayerId(triple);
        if (!storageLayerId.HasValue)
        {
            return (0, null, null, StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer {layerId} in service '{serviceId}' is not available for spatial analytics."));
        }

        return (storageLayerId.Value, triple.Resource, triple.Service, null);
    }

    private static IResult CreateResourceLookupError(
        HttpContext context,
        ResourceValidationResult<MetadataV2ServiceLayerTriple> resourceResult)
    {
        var errorMessage = resourceResult.ErrorMessage ?? "Resource not found.";
        return resourceResult.ErrorCode == ResourceValidationError.InvalidIdentifier
            ? StandardErrorHelpers.CreateBadRequest(context, errorMessage)
            : StandardErrorHelpers.CreateNotFound(context, errorMessage);
    }

    private static int? ResolveRestStorageLayerId(MetadataV2ServiceLayerTriple triple)
        => triple.StorageLayerId
            ?? (triple.Snapshot is not null
                ? triple.Snapshot.ResolveStorageLayerId(triple.Publication, triple.Resource)
                : null);

    private static async Task<(int LayerId, MetadataV2Object? Resource, IResult? Error)> ValidateOgcResourceAsync(
        HttpContext context, string collectionId, CancellationToken cancellationToken)
    {
        var layerValidation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId,
            requiredProtocol: OgcFeaturesProtocolName,
            cancellationToken: cancellationToken);
        if (!layerValidation.IsValid)
        {
            return (0, null, layerValidation.ErrorResult!);
        }

        var storageLayerId = layerValidation.Snapshot is not null && layerValidation.Publication is not null
            ? layerValidation.Snapshot.ResolveStorageLayerId(layerValidation.Publication, layerValidation.Resource)
            : null;
        if (!storageLayerId.HasValue)
        {
            return (0, null, StandardErrorHelpers.CreateNotFound(
                context,
                $"Collection '{collectionId}' is not available for spatial analytics."));
        }

        return (storageLayerId.Value, layerValidation.Resource!, null);
    }

    private static bool IsProtocolEnabled(MetadataV2Service service, string protocol)
        => service.Protocols.Any(enabled =>
            string.Equals(enabled, protocol, StringComparison.OrdinalIgnoreCase));

    private static Activity? StartAnalyticsActivity(string operation, string protocol, string? serviceId, int layerId)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity($"honua.analytics.{operation}");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, protocol);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, operation);
        if (serviceId != null)
        {
            activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        }
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);
        return activity;
    }

    private static (bool InputTruncated, bool ResultTruncated) DetectOverflow(
        int inputRowCount, int outputRowCount, int maxInputFeatures, int? maxOutputRows)
    {
        var inputTruncated = inputRowCount > maxInputFeatures;
        var resultTruncated = maxOutputRows.HasValue && outputRowCount > maxOutputRows.Value;
        return (inputTruncated, resultTruncated);
    }

    // An empty aggregate has no _inputCount row, so a false truncation flag does not prove every input was examined.
    private static int ExtractInputCount(ref ImmutableArray<IReadOnlyDictionary<string, object?>> rows)
    {
        if (rows.IsDefaultOrEmpty)
        {
            return 0;
        }

        if (!rows[0].TryGetValue("_inputCount", out var raw) || raw == null)
        {
            return 0;
        }

        var inputCount = Convert.ToInt32(raw, CultureInfo.InvariantCulture);

        // Strip "_inputCount" from every row so MapRowToFeature does not surface
        // it as a feature property. Reuse the case-insensitive equality the
        // dictionary already provides instead of allocating a fresh comparer.
        rows = rows
            .Select(row =>
            {
                var copy = new Dictionary<string, object?>(row);
                copy.Remove("_inputCount");
                return (IReadOnlyDictionary<string, object?>)copy;
            })
            .ToImmutableArray();
        return inputCount;
    }

    private static ImmutableArray<IReadOnlyDictionary<string, object?>> TrimOverflowRows(
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows,
        int maxInputFeatures,
        int? maxOutputRows)
    {
        var limit = maxOutputRows ?? maxInputFeatures;
        if (rows.Length <= limit)
        {
            return rows;
        }

        return rows.Take(limit).ToImmutableArray();
    }

    private const int MaxAnalyticsFieldNameLength = 128;

    private static bool IsValidAnalyticsFieldName(string? fieldName)
    {
        if (string.IsNullOrEmpty(fieldName) || fieldName.Length > MaxAnalyticsFieldNameLength)
        {
            return false;
        }

        var first = fieldName[0];
        if (!char.IsAsciiLetter(first) && first != '_')
        {
            return false;
        }

        for (var i = 1; i < fieldName.Length; i++)
        {
            var c = fieldName[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static IResult? ValidateFieldNameList(HttpContext context, string parameterName, string[] fields)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (!IsValidAnalyticsFieldName(fields[i]))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Invalid {parameterName}",
                    [$"{parameterName} entries must be valid field identifiers."]);
            }
        }

        return null;
    }

    private static void LogRequestFailed(ILogger? logger, (string Operation, int LayerId) target, Exception exception)
    {
        if (logger == null)
        {
            return;
        }

        var safeMessage = LogValueRedactor.SanitizeForLog(exception.Message);
        SpatialAnalyticsLog.RequestFailed(
            logger,
            target.Operation,
            target.LayerId,
            safeMessage,
            exception is ArgumentException ? null : exception);
    }

    // A reader fault that is not a validation error is a 500, so callers are not told the request was invalid.
    internal static IResult CreateReaderFailureResult(HttpContext context, string operation, Exception exception)
    {
        if (exception is NotSupportedException)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                $"Spatial analytics {operation} is not supported for this layer",
                [LogValueRedactor.SanitizeForLog(exception.Message)]);
        }

        if (exception is ArgumentException)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Spatial analytics {operation} failed",
                [LogValueRedactor.SanitizeForLog(exception.Message)]);
        }

        if (exception is ResourceAccessDeniedException or MaskedFieldReferenceException)
        {
            return StandardErrorHelpers.CreateFromException(context, exception);
        }

        return StandardErrorHelpers.CreateInternalServerError(
            context,
            $"Spatial analytics {operation} failed",
            ["Spatial analytics request failed."]);
    }
}
