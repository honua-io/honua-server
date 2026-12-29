// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

public static partial class FeatureAttributeValidator
{
    private const string CanonicalDateFormat = "yyyy'-'MM'-'dd";
    private const string CanonicalWholeSecondTimeFormat = "HH':'mm':'ss";
    private const string CanonicalFractionalTimeFormat = "HH':'mm':'ss'.'FFFFFFF";
    private const string CanonicalWholeSecondUtcFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";
    private const string CanonicalFractionalUtcFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'FFFFFFF'Z'";

    public static string FormatCanonicalDateTime(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.Ticks % TimeSpan.TicksPerSecond == 0
            ? utc.ToString(CanonicalWholeSecondUtcFormat, CultureInfo.InvariantCulture)
            : utc.ToString(CanonicalFractionalUtcFormat, CultureInfo.InvariantCulture);
    }

    public static string FormatCanonicalDate(DateOnly value)
        => value.ToString(CanonicalDateFormat, CultureInfo.InvariantCulture);

    public static string FormatCanonicalTime(TimeOnly value)
        => value.Ticks % TimeSpan.TicksPerSecond == 0
            ? value.ToString(CanonicalWholeSecondTimeFormat, CultureInfo.InvariantCulture)
            : value.ToString(CanonicalFractionalTimeFormat, CultureInfo.InvariantCulture);

    internal static string? TryCanonicalizeTemporalValue(
        MetadataV2FieldType fieldType,
        object? value,
        AttributeValidationProfile profile)
    {
        if (value is null)
        {
            return null;
        }

        return fieldType switch
        {
            MetadataV2FieldType.DateTime => TryCanonicalizeDateTime(value, profile),
            MetadataV2FieldType.Date => TryCanonicalizeDate(value, profile),
            MetadataV2FieldType.Time => TryCanonicalizeTime(value),
            _ => null
        };
    }

    private static string? ValidateDateTimeValue(string fieldName, object value, AttributeValidationProfile profile)
    {
        if (TryCanonicalizeDateTime(value, profile) is not null)
        {
            return null;
        }

        return value is string
            ? $"Field '{fieldName}' must be a valid date-time string."
            : $"Field '{fieldName}' must be a valid date-time value.";
    }

    private static string? ValidateDateValue(string fieldName, object value, AttributeValidationProfile profile)
    {
        if (TryCanonicalizeDate(value, profile) is not null)
        {
            return null;
        }

        return value is string
            ? $"Field '{fieldName}' must be a valid date string."
            : $"Field '{fieldName}' must be a valid date value.";
    }

    private static string? TryCanonicalizeDateTime(object value, AttributeValidationProfile profile)
    {
        switch (value)
        {
            case DateTimeOffset offset:
                return FormatCanonicalDateTime(offset);
            case DateTime dateTime:
                return FormatCanonicalDateTime(ToUtcOffset(dateTime));
            case string stringValue when DateTimeOffset.TryParse(
                stringValue,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed):
                return FormatCanonicalDateTime(parsed);
            case not null when profile == AttributeValidationProfile.GeoServices &&
                ReadEpochMilliseconds(value) is { } epochMs &&
                ExactAttributeValues.ToUtcInstant(epochMs) is { } instant:
                return FormatCanonicalDateTime(new DateTimeOffset(instant, TimeSpan.Zero));
            default:
                return null;
        }
    }

    private static string? TryCanonicalizeDate(object value, AttributeValidationProfile profile)
    {
        switch (value)
        {
            case DateOnly dateOnly:
                return FormatCanonicalDate(dateOnly);
            case DateTime dateTime:
                return FormatCanonicalDate(DateOnly.FromDateTime(ToUtcOffset(dateTime).UtcDateTime));
            case DateTimeOffset offset:
                return FormatCanonicalDate(DateOnly.FromDateTime(offset.UtcDateTime));
            case string stringValue:
                if (DateOnly.TryParse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                {
                    return FormatCanonicalDate(parsedDate);
                }
                if (DateTimeOffset.TryParse(
                    stringValue,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedOffset))
                {
                    return FormatCanonicalDate(DateOnly.FromDateTime(parsedOffset.UtcDateTime));
                }
                return null;
            case not null when profile == AttributeValidationProfile.GeoServices &&
                ReadEpochMilliseconds(value) is { } epochMs &&
                ExactAttributeValues.ToUtcInstant(epochMs) is { } instant:
                return FormatCanonicalDate(DateOnly.FromDateTime(instant));
            default:
                return null;
        }
    }

    private static DateTimeOffset ToUtcOffset(DateTime value)
        => new(DateTime.SpecifyKind(
            value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value,
            DateTimeKind.Utc));

    private static long? ReadEpochMilliseconds(object value) => value switch
    {
        long number => number,
        int number => number,
        short number => number,
        byte number => number,
        sbyte number => number,
        ushort number => number,
        uint number => number,
        ulong number when number <= long.MaxValue => (long)number,
        decimal number when IsWholeDecimalEpochInRange(number) => (long)number,
        double number when IsWholeEpochInRange(number) => (long)number,
        float number when IsWholeEpochInRange(number) => (long)number,
        _ => null
    };

    private static bool IsWholeDecimalEpochInRange(decimal number)
        => number == decimal.Truncate(number)
            && number >= ExactAttributeValues.MinEpochMilliseconds
            && number <= ExactAttributeValues.MaxUtcEpochMilliseconds;

    private static bool IsWholeEpochInRange(double value)
    {
        if (!double.IsFinite(value) ||
            value < ExactAttributeValues.MinEpochMilliseconds ||
            value > ExactAttributeValues.MaxUtcEpochMilliseconds)
        {
            return false;
        }

        var residual = value - Math.Truncate(value);
        return BitConverter.DoubleToInt64Bits(residual + 0d) == 0L;
    }

    private static string? TryCanonicalizeTime(object value)
    {
        switch (value)
        {
            case TimeOnly timeOnly:
                return FormatCanonicalTime(timeOnly);
            case TimeSpan timeSpan when timeSpan >= TimeSpan.Zero && timeSpan < TimeSpan.FromDays(1):
                return FormatCanonicalTime(TimeOnly.FromTimeSpan(timeSpan));
            case string stringValue:
                if (TimeOnly.TryParse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTime))
                {
                    return FormatCanonicalTime(parsedTime);
                }
                if (TimeSpan.TryParse(stringValue, CultureInfo.InvariantCulture, out var parsedSpan) &&
                    parsedSpan >= TimeSpan.Zero &&
                    parsedSpan < TimeSpan.FromDays(1))
                {
                    return FormatCanonicalTime(TimeOnly.FromTimeSpan(parsedSpan));
                }
                return null;
            default:
                return null;
        }
    }

    private static string? ValidateTimeValue(string fieldName, object value)
    {
        if (value is TimeOnly || value is TimeSpan)
        {
            return null;
        }
        if (value is string stringValue)
        {
            if (TimeOnly.TryParse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                return null;
            }
            if (TimeSpan.TryParse(stringValue, CultureInfo.InvariantCulture, out _))
            {
                return null;
            }
            return $"Field '{fieldName}' must be a valid time string.";
        }
        return $"Field '{fieldName}' must be a valid time value.";
    }

}
