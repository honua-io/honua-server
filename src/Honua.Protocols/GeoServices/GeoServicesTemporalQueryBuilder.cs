// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.GeoServices;

internal static class GeoServicesTemporalQueryBuilder
{
    internal enum TimeRelation
    {
        Intersects,
        Overlaps,
        Within,
        Contains,
        Disjoint,
        Before,
        After,
        Equals,
        Starts,
        StartedBy,
        Finishes,
        FinishedBy,
        Meets,
        MetBy,
        OverlapsStartWithinEnd,
        OverlapsEndWithinStart,

        // GSR start/end-relative relations (ArcObjects esriTimeRelation vocabulary).
        // GSR clients (desktop clients, Python and mobile SDKs) send these
        // spellings on time-aware queries; map them onto the interval engine so the
        // queries succeed instead of returning HTTP 400. The feature interval is
        // [start, COALESCE(end, start)] and the query interval is [queryStart, queryEnd].
        // Feature start time is after the query start time.
        AfterStartTime,
        // Feature ends before the query start time.
        BeforeStartTime,
        // Feature start time is after the query end time.
        AfterEndTime,
        // Feature ends before the query end time.
        BeforeEndTime
    }

    private readonly record struct TemporalQueryRequest
    {
        public required string Time { get; init; }
        public string? TimeRelation { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required Func<MetadataV2Object, TemporalExtentHelpers.MetadataV2TemporalFieldSelection?> ResolveTemporalFields { get; init; }
    }

    // A non-empty time filter on a resource that is not time-enabled is rejected, which diverges from GSR ignoring that filter, and time=null,null stays a no-op.
    internal static FilterExpression? BuildTemporalExpression(
        string? time,
        string? timeRelation,
        MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (string.IsNullOrWhiteSpace(time))
        {
            return null;
        }

        return BuildTemporalExpressionCoreV2(new TemporalQueryRequest
        {
            Time = time,
            TimeRelation = timeRelation,
            Resource = resource,
            ResolveTemporalFields = static target =>
                TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(target, out var selection) ? selection : null,
        });
    }

    // For server-built temporal predicates where caller filters are validated separately against visible fields.
    internal static FilterExpression? BuildServerTemporalExpression(
        string? time,
        string? timeRelation,
        MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (string.IsNullOrWhiteSpace(time))
        {
            return null;
        }

        return BuildTemporalExpressionCoreV2(new TemporalQueryRequest
        {
            Time = time,
            TimeRelation = timeRelation,
            Resource = resource,
            ResolveTemporalFields = TemporalExtentHelpers.ResolveConfiguredTemporalFieldsV2,
        });
    }

    private static FilterExpression? BuildTemporalExpressionCoreV2(TemporalQueryRequest request)
    {
        var (time, timeRelation, resource) = (request.Time, request.TimeRelation, request.Resource);
        if (!TryParseTimeParameter(time, out var startTime, out var endTime))
        {
            throw new ArgumentException($"Invalid time parameter format: {time}");
        }

        if (startTime is null && endTime is null)
        {
            return null;
        }

        if (request.ResolveTemporalFields(resource) is not { } selection)
        {
            // Honua's temporal-animation contract (docs/gis/temporal-animation-api.md,
            // "Empty-range and non-time-aware behavior") deliberately REJECTS a non-empty
            // time= filter against a layer that is not time-enabled, rather than silently
            // ignoring it or falling back to an arbitrary date field. Surface a 400 so
            // clients learn the layer has no temporal dimension. (This is an intentional,
            // documented divergence from the GSR lenient "ignore time" behavior.)
            throw new ArgumentException(
                "The time parameter is not supported: this layer is not time-aware (no timeInfo / temporal fields).");
        }

        var startField = FindV2Field(resource, selection.StartFieldName)
            ?? throw new ArgumentException(
                $"Resource '{resource.Metadata.Name}' temporal start field '{selection.StartFieldName}' is not present in the schema.");
        MetadataV2Field? endField = null;
        if (!string.IsNullOrWhiteSpace(selection.EndFieldName))
        {
            endField = FindV2Field(resource, selection.EndFieldName!);
        }

        var relation = ParseTimeRelation(timeRelation);
        var queryStart = ToTemporalLiteralV2(startTime, startField.Type);
        var queryEnd = ToTemporalLiteralV2(endTime, startField.Type);

        var startExpression = new PropertyReference(startField.Name);
        FilterExpression endExpression = endField == null
            ? startExpression
            : new FunctionCall(
                "COALESCE",
                new FilterExpression[]
                {
                    new PropertyReference(endField.Name),
                    startExpression
                });

        return BuildTemporalRelationExpression(relation, startExpression, endExpression, queryStart, queryEnd);
    }

    private static MetadataV2Field? FindV2Field(MetadataV2Object resource, string fieldName)
    {
        return resource.SchemaFields.FirstOrDefault(field =>
            string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase));
    }

    private static Literal? ToTemporalLiteralV2(DateTimeOffset? value, MetadataV2FieldType fieldType)
    {
        if (!value.HasValue)
        {
            return null;
        }

        if (fieldType == MetadataV2FieldType.Date)
        {
            return new Literal(DateOnly.FromDateTime(value.Value.UtcDateTime), LiteralType.Date);
        }

        return new Literal(value.Value, LiteralType.DateTime);
    }

    internal static TimeRelation ParseTimeRelation(string? timeRelation)
    {
        if (string.IsNullOrWhiteSpace(timeRelation))
        {
            return TimeRelation.Intersects;
        }

        return timeRelation.Trim().ToLowerInvariant() switch
        {
            "esritimerelationintersects" or "intersects" => TimeRelation.Intersects,
            "esritimerelationoverlaps" or "overlaps" => TimeRelation.Overlaps,
            "esritimerelationwithin" or "within" => TimeRelation.Within,
            "esritimerelationcontains" or "contains" => TimeRelation.Contains,
            "esritimerelationdisjoint" or "disjoint" => TimeRelation.Disjoint,
            "esritimerelationbefore" or "before" => TimeRelation.Before,
            "esritimerelationafter" or "after" => TimeRelation.After,
            "esritimerelationequals" or "equals" => TimeRelation.Equals,
            "esritimerelationstarts" or "starts" => TimeRelation.Starts,
            "esritimerelationstartedby" or "startedby" => TimeRelation.StartedBy,
            "esritimerelationfinishes" or "finishes" => TimeRelation.Finishes,
            "esritimerelationfinishedby" or "finishedby" => TimeRelation.FinishedBy,
            "esritimerelationmeets" or "meets" => TimeRelation.Meets,
            "esritimerelationmetby" or "metby" => TimeRelation.MetBy,
            "esritimerelationoverlapsstartwithinend" or "overlapsstartwithinend" => TimeRelation.OverlapsStartWithinEnd,
            "esritimerelationoverlapsendwithinstart" or "overlapsendwithinstart" => TimeRelation.OverlapsEndWithinStart,
            "esritimerelationafterstarttime" or "afterstarttime" => TimeRelation.AfterStartTime,
            "esritimerelationbeforestarttime" or "beforestarttime" => TimeRelation.BeforeStartTime,
            "esritimerelationafterendtime" or "afterendtime" => TimeRelation.AfterEndTime,
            "esritimerelationbeforeendtime" or "beforeendtime" => TimeRelation.BeforeEndTime,
            _ => throw new ArgumentException($"Unsupported timeRelation '{timeRelation}'.")
        };
    }

    internal static FilterExpression? BuildTemporalRelationExpression(
        TimeRelation relation,
        FilterExpression startExpression,
        FilterExpression endExpression,
        Literal? queryStart,
        Literal? queryEnd)
    {
        var startLessThan = Compare(endExpression, BinaryOperator.LessThan, queryStart);
        var startGreaterThan = Compare(startExpression, BinaryOperator.GreaterThan, queryEnd);
        var disjoint = Or(startLessThan, startGreaterThan);

        return relation switch
        {
            TimeRelation.Intersects => disjoint == null ? null : new UnaryExpression(UnaryOperator.Not, disjoint),
            TimeRelation.Disjoint => disjoint,
            TimeRelation.Before => CompareRequired(endExpression, BinaryOperator.LessThan, queryStart, relation, "start"),
            TimeRelation.After => CompareRequired(startExpression, BinaryOperator.GreaterThan, queryEnd, relation, "end"),
            TimeRelation.Equals => AndRequired(
                CompareRequired(startExpression, BinaryOperator.Equal, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.Equal, queryEnd, relation, "end"),
                relation),
            TimeRelation.Contains => AndRequired(
                CompareRequired(startExpression, BinaryOperator.LessThan, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.GreaterThan, queryEnd, relation, "end"),
                relation),
            TimeRelation.Within => AndRequired(
                CompareRequired(startExpression, BinaryOperator.GreaterThan, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.LessThan, queryEnd, relation, "end"),
                relation),
            TimeRelation.Starts => AndRequired(
                CompareRequired(startExpression, BinaryOperator.Equal, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.LessThan, queryEnd, relation, "end"),
                relation),
            TimeRelation.StartedBy => AndRequired(
                CompareRequired(startExpression, BinaryOperator.Equal, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.GreaterThan, queryEnd, relation, "end"),
                relation),
            TimeRelation.Finishes => AndRequired(
                CompareRequired(endExpression, BinaryOperator.Equal, queryEnd, relation, "end"),
                CompareRequired(startExpression, BinaryOperator.GreaterThan, queryStart, relation, "start"),
                relation),
            TimeRelation.FinishedBy => AndRequired(
                CompareRequired(endExpression, BinaryOperator.Equal, queryEnd, relation, "end"),
                CompareRequired(startExpression, BinaryOperator.LessThan, queryStart, relation, "start"),
                relation),
            TimeRelation.Meets => CompareRequired(endExpression, BinaryOperator.Equal, queryStart, relation, "start"),
            TimeRelation.MetBy => CompareRequired(startExpression, BinaryOperator.Equal, queryEnd, relation, "end"),
            TimeRelation.Overlaps => Or(
                BuildOverlapStartWithinEnd(startExpression, endExpression, queryStart, queryEnd, relation),
                BuildOverlapEndWithinStart(startExpression, endExpression, queryStart, queryEnd, relation)),
            TimeRelation.OverlapsStartWithinEnd => BuildOverlapStartWithinEnd(startExpression, endExpression, queryStart, queryEnd, relation),
            TimeRelation.OverlapsEndWithinStart => BuildOverlapEndWithinStart(startExpression, endExpression, queryStart, queryEnd, relation),
            TimeRelation.AfterStartTime => CompareRequired(startExpression, BinaryOperator.GreaterThan, queryStart, relation, "start"),
            TimeRelation.BeforeStartTime => CompareRequired(endExpression, BinaryOperator.LessThan, queryStart, relation, "start"),
            TimeRelation.AfterEndTime => CompareRequired(startExpression, BinaryOperator.GreaterThan, queryEnd, relation, "end"),
            TimeRelation.BeforeEndTime => CompareRequired(endExpression, BinaryOperator.LessThan, queryEnd, relation, "end"),
            _ => throw new ArgumentException($"Unsupported timeRelation '{relation}'.")
        };
    }

    internal static BinaryExpression? BuildOverlapStartWithinEnd(
        FilterExpression startExpression,
        FilterExpression endExpression,
        Literal? queryStart,
        Literal? queryEnd,
        TimeRelation relation)
    {
        return AndRequired(
            CompareRequired(startExpression, BinaryOperator.LessThan, queryStart, relation, "start"),
            AndRequired(
                CompareRequired(endExpression, BinaryOperator.GreaterThan, queryStart, relation, "start"),
                CompareRequired(endExpression, BinaryOperator.LessThan, queryEnd, relation, "end"),
                relation),
            relation);
    }

    internal static BinaryExpression? BuildOverlapEndWithinStart(
        FilterExpression startExpression,
        FilterExpression endExpression,
        Literal? queryStart,
        Literal? queryEnd,
        TimeRelation relation)
    {
        return AndRequired(
            CompareRequired(startExpression, BinaryOperator.GreaterThan, queryStart, relation, "start"),
            AndRequired(
                CompareRequired(startExpression, BinaryOperator.LessThan, queryEnd, relation, "end"),
                CompareRequired(endExpression, BinaryOperator.GreaterThan, queryEnd, relation, "end"),
                relation),
            relation);
    }

    internal static BinaryExpression? Compare(FilterExpression left, BinaryOperator op, Literal? right)
    {
        if (right == null)
        {
            return null;
        }

        return new BinaryExpression(left, op, right);
    }

    internal static BinaryExpression CompareRequired(
        FilterExpression left,
        BinaryOperator op,
        Literal? right,
        TimeRelation relation,
        string requiredPart)
    {
        if (right == null)
        {
            throw new ArgumentException($"timeRelation '{relation}' requires a {requiredPart} time value.");
        }

        return new BinaryExpression(left, op, right);
    }

    internal static BinaryExpression AndRequired(FilterExpression left, FilterExpression right, TimeRelation relation)
    {
        _ = relation;
        return new BinaryExpression(left, BinaryOperator.And, right);
    }

    internal static FilterExpression? Or(FilterExpression? left, FilterExpression? right)
    {
        if (left == null)
        {
            return right;
        }

        if (right == null)
        {
            return left;
        }

        return new BinaryExpression(left, BinaryOperator.Or, right);
    }

    internal static bool TryParseTimeParameter(string timeParam, out DateTimeOffset? start, out DateTimeOffset? end)
    {
        start = null;
        end = null;

        if (string.IsNullOrWhiteSpace(timeParam))
        {
            return false;
        }

        var trimmed = timeParam.Trim();
        if ((trimmed.StartsWith('[') || trimmed.EndsWith(']'))
            && !TryUnwrapBracketedExtent(trimmed, out timeParam))
        {
            return false;
        }

        if (timeParam.Contains(','))
        {
            var parts = timeParam.Split(',', 2, StringSplitOptions.None);
            if (parts.Length != 2)
            {
                return false;
            }

            if (!TryParseOptionalTime(parts[0].Trim(), out start))
            {
                return false;
            }

            if (!TryParseOptionalTime(parts[1].Trim(), out end))
            {
                return false;
            }

            // Both bounds null is the documented "no temporal filter" form
            // (docs/gis/temporal-animation-api.md): time=null,null parses as a
            // valid no-op rather than an error so callers can treat it the
            // same as omitting the parameter. Callers must still check
            // (start, end) before constructing a real filter.
            if (start.HasValue && end.HasValue && start.Value > end.Value)
            {
                return false;
            }

            return true;
        }

        if (!TryParseSingleTime(timeParam, out start))
        {
            return false;
        }

        end = start;
        return true;
    }

    private static bool TryUnwrapBracketedExtent(string value, out string extent)
    {
        extent = string.Empty;

        if (value.Length < 2 || value[0] != '[' || value[^1] != ']')
        {
            return false;
        }

        var parts = value[1..^1].Split(',');
        if (parts.Length != 2)
        {
            return false;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0 || part.Contains('[') || part.Contains(']'))
            {
                return false;
            }

            if (part.Contains('"'))
            {
                if (part.Length < 3 || part[0] != '"' || part.IndexOf('"', 1) != part.Length - 1)
                {
                    return false;
                }

                part = part[1..^1];
            }

            parts[i] = part;
        }

        extent = string.Concat(parts[0], ",", parts[1]);
        return true;
    }

    internal static bool TryParseOptionalTime(string timeValue, out DateTimeOffset? time)
    {
        time = null;

        if (string.IsNullOrWhiteSpace(timeValue) ||
            string.Equals(timeValue, "null", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return TryParseSingleTime(timeValue, out time);
    }

    internal static bool TryParseSingleTime(string timeValue, out DateTimeOffset? time)
    {
        time = null;

        if (string.IsNullOrWhiteSpace(timeValue))
        {
            return false;
        }

        if (long.TryParse(timeValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMs))
        {
            try
            {
                time = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                // FromUnixTimeMilliseconds only throws when the value falls outside the
                // representable DateTimeOffset range; this is a Try-pattern parse, so an
                // out-of-range input is reported as a normal parse failure, not an error.
                return false;
            }
        }

        if (DateTimeOffset.TryParse(
            timeValue,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsedTime))
        {
            time = parsedTime;
            return true;
        }

        return false;
    }
}
