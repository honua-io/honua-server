// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Services;

namespace Honua.Server.Features.Admin.Share;

internal static partial class ShareAdminEndpoints
{
    private static bool TryNormalizeDestinationConfig(
        IReadOnlyDictionary<string, string>? input,
        out Dictionary<string, string> config,
        out string error)
    {
        config = new Dictionary<string, string>(StringComparer.Ordinal);
        error = string.Empty;

        if (input is null)
        {
            return true;
        }

        foreach (var pair in input)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                error = "destinationConfig keys cannot be empty.";
                return false;
            }

            var key = pair.Key.Trim();
            var value = pair.Value?.Trim();
            if (value is null)
            {
                error = $"destinationConfig.{key} cannot be null.";
                return false;
            }

            if (IsRawSecretEntry(key, value))
            {
                error = $"destinationConfig.{key} appears to contain raw secret material; use a secretRef or credentialRef instead.";
                return false;
            }

            config[key] = value;
        }

        return true;
    }

    private static Dictionary<string, string> SanitizeConfigForRead(IReadOnlyDictionary<string, string> config)
    {
        var sanitized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in config)
        {
            sanitized[pair.Key] = IsRawSecretEntry(pair.Key, pair.Value) ? "redacted" : pair.Value;
        }

        return sanitized;
    }

    private static bool IsRawSecretEntry(string key, string value) =>
        !IsSecretReferenceKey(key)
        && (IsSecretMaterialKey(key) || ConfigurationSecretRedactor.LooksCredentialBearing(value));

    private static bool IsSecretReferenceKey(string key)
    {
        var normalized = NormalizeConfigKey(key);
        return normalized.EndsWith("ref", StringComparison.Ordinal)
            || normalized.EndsWith("reference", StringComparison.Ordinal);
    }

    private static bool IsSecretMaterialKey(string key)
    {
        var normalized = NormalizeConfigKey(key);
        return normalized.Contains("password", StringComparison.Ordinal)
            || normalized.Contains("secret", StringComparison.Ordinal)
            || normalized.Contains("token", StringComparison.Ordinal)
            || normalized.Contains("privatekey", StringComparison.Ordinal)
            || normalized.Contains("accesskey", StringComparison.Ordinal)
            || normalized.Contains("apikey", StringComparison.Ordinal)
            || normalized.Contains("connectionstring", StringComparison.Ordinal)
            || normalized.Contains("dsn", StringComparison.Ordinal)
            || normalized.Contains("credential", StringComparison.Ordinal)
            || normalized.Contains("authorization", StringComparison.Ordinal)
            || normalized.Contains("sharedaccess", StringComparison.Ordinal);
    }

    private static string NormalizeConfigKey(string key)
    {
        var normalized = new char[key.Length];
        var length = 0;
        foreach (var ch in key)
        {
            if (ch is '-' or '_' or '.' or ' ')
            {
                continue;
            }

            normalized[length] = char.ToLowerInvariant(ch);
            length++;
        }

        return new string(normalized, 0, length);
    }

    private static bool TryParseRequiredEnum<TEnum>(string? value, out TEnum parsed, out string error)
        where TEnum : struct, Enum
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = $"{typeof(TEnum).Name} value is required.";
            return false;
        }

        return TryParseEnum(value, out parsed, out error);
    }

    private static bool TryParseOptionalEnum<TEnum>(string? value, out TEnum? parsed, out string error)
        where TEnum : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = string.Empty;
            return true;
        }

        if (!TryParseEnum(value, out TEnum enumValue, out error))
        {
            return false;
        }

        parsed = enumValue;
        return true;
    }

    private static bool TryParseEnum<TEnum>(string value, out TEnum parsed, out string error)
        where TEnum : struct, Enum
    {
        parsed = default;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            || !Enum.TryParse(value.Trim(), ignoreCase: true, out parsed)
            || !Enum.IsDefined(parsed))
        {
            error = $"{value} is not a valid {typeof(TEnum).Name}.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryValidateCursor(string? cursor, out string error)
    {
        if (!string.IsNullOrWhiteSpace(cursor) && !ShareCursor.TryDecode(cursor, out _, out _))
        {
            error = "cursor is invalid.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static int ClampLimit(int? limit)
        => Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize);

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult BadRequest(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, "Bad Request", detail);

    private static IResult NotFound(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Not Found", detail);

    private static IResult Conflict(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict, "Conflict", detail);

    private static IResult Unavailable(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status503ServiceUnavailable, "Service Unavailable", detail);

    private static IResult ServerError(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "Internal Server Error", detail);

    private static IResult UnprocessableDestination(HttpContext context, ShareExportDestinationStatus status)
        => status == ShareExportDestinationStatus.NotConfigured
            ? ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status422UnprocessableEntity,
                "share-export-destination-not-configured",
                "The Share export destination is known but is not configured for this environment.")
            : ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status422UnprocessableEntity,
                "share-export-destination-unsupported",
                "The Share export destination has no registered worker in this build.");

    private static bool TryBuildDefinition(
        HttpContext context,
        ShareExportDefinitionRequest request,
        string exportId,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset? lastRunAt,
        DateTimeOffset? nextRunAt,
        IShareExportDestinationResolver destinationResolver,
        out ShareExportDefinition definition,
        out IResult problem)
    {
        definition = null!;
        problem = Results.Empty;

        if (string.IsNullOrWhiteSpace(request.ServiceName))
        {
            problem = BadRequest(context, "serviceName is required.");
            return false;
        }

        if (request.ServiceLayerIndexError is { } indexError)
        {
            problem = BadRequest(context, indexError);
            return false;
        }

        if (request.ServiceLayerIndex < 0)
        {
            problem = BadRequest(context, "serviceLayerIndex must be zero or greater.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Format))
        {
            problem = BadRequest(context, "format is required.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Schedule))
        {
            problem = BadRequest(context, "schedule is required.");
            return false;
        }

        if (!TryParseRequiredEnum(request.DestinationType, out ShareExportDestinationType destinationType, out var destinationError))
        {
            problem = BadRequest(context, destinationError);
            return false;
        }

        if (!TryParseOptionalEnum(request.ScheduleState, out ShareExportScheduleState? scheduleState, out var stateError))
        {
            problem = BadRequest(context, stateError);
            return false;
        }

        if (!TryNormalizeDestinationConfig(request.DestinationConfig, out var config, out var configError))
        {
            problem = BadRequest(context, configError);
            return false;
        }

        definition = new ShareExportDefinition
        {
            ExportId = exportId,
            ResourceId = NullIfWhiteSpace(request.ResourceId),
            ServiceName = request.ServiceName.Trim(),
            LayerId = request.ServiceLayerIndex,
            DisplayName = NullIfWhiteSpace(request.DisplayName),
            DestinationType = destinationType,
            DestinationStatus = destinationResolver.Resolve(destinationType),
            DestinationConfig = config,
            Format = request.Format.Trim(),
            Schedule = request.Schedule.Trim(),
            ScheduleState = scheduleState ?? ShareExportScheduleState.Active,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            LastRunAt = lastRunAt,
            NextRunAt = nextRunAt
        };

        return true;
    }

    private static bool TryBuildTrafficQuery(
        HttpContext context,
        TimeProvider timeProvider,
        ShareItemRef? itemRef,
        string? periodStart,
        string? periodEnd,
        int? bucketMinutes,
        out ShareTrafficQuery query,
        out IResult problem)
    {
        query = null!;
        problem = Results.Empty;

        var end = string.IsNullOrWhiteSpace(periodEnd)
            ? timeProvider.GetUtcNow()
            : default;
        if (!string.IsNullOrWhiteSpace(periodEnd)
            && !DateTimeOffset.TryParse(periodEnd, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out end))
        {
            problem = BadRequest(context, "periodEnd must be an ISO-8601 date/time.");
            return false;
        }

        var start = string.IsNullOrWhiteSpace(periodStart)
            ? end.AddHours(-DefaultTrafficHours)
            : default;
        if (!string.IsNullOrWhiteSpace(periodStart)
            && !DateTimeOffset.TryParse(periodStart, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out start))
        {
            problem = BadRequest(context, "periodStart must be an ISO-8601 date/time.");
            return false;
        }

        if (start >= end)
        {
            problem = BadRequest(context, "periodStart must be before periodEnd.");
            return false;
        }

        var effectiveBucketMinutes = bucketMinutes ?? DefaultBucketMinutes;
        if (effectiveBucketMinutes <= 0)
        {
            problem = BadRequest(context, "bucketMinutes must be greater than zero.");
            return false;
        }

        var bucketDuration = TimeSpan.FromMinutes(effectiveBucketMinutes);

        // The series stores emit one bucket per step while cursor < periodEnd, i.e. a ceiling
        // count of ceil(range / bucketDuration). Guard against that exact emitted count (not the
        // floor) so a range of MaxTrafficBuckets buckets plus a partial tick cannot slip through
        // as one bucket over the documented cap. Ceiling division avoids the overflow a
        // MaxTrafficBuckets * bucketTicks multiplication would risk for very large bucket widths.
        var rangeTicks = (end - start).Ticks;
        var bucketTicks = bucketDuration.Ticks;
        var bucketCount = rangeTicks / bucketTicks;
        if (rangeTicks % bucketTicks != 0)
        {
            bucketCount++;
        }

        if (bucketCount > MaxTrafficBuckets)
        {
            problem = BadRequest(context, $"Traffic series cannot exceed {MaxTrafficBuckets.ToString(CultureInfo.InvariantCulture)} buckets.");
            return false;
        }

        query = new ShareTrafficQuery
        {
            ItemRef = itemRef,
            PeriodStart = start.ToUniversalTime(),
            PeriodEnd = end.ToUniversalTime(),
            BucketDuration = bucketDuration
        };
        return true;
    }
}
