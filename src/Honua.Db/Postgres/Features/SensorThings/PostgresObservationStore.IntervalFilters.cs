// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Core.Queries.Filters;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.SensorThings;

internal sealed partial class PostgresObservationStore
{
    private sealed partial class SensingFilterVisitor
    {
        // The filter lexer never produces '#', so a request cannot name these paths itself.
        private const string StartBound = "#start";
        private const string EndBound = "#end";
        private const string DatastreamNavigation = "Datastream/";

        private const string InstantWithOffset = "^[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}(:[0-9]{2}([.][0-9]+)?)?(Z|[+-][0-9]{2}(:?[0-9]{2})?)$";
        private const string InstantWithoutOffset = "^[0-9]{4}-[0-9]{2}-[0-9]{2}([T ][0-9]{2}:[0-9]{2}(:[0-9]{2}([.][0-9]+)?)?)?$";

        private readonly record struct TimeBounds(string Start, string End)
        {
            public bool IsInstant => Start == End;
        }

        private static bool IsInterval(string set, string path)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0) return SensorThingsRelationships.For(set).TryGetValue(path[..slash], out var relation) && IsInterval(relation.Target, path[(slash + 1)..]);
            return (set, path) is ("Datastreams", "phenomenonTime" or "resultTime")
                || (set == "Observations" && path.Equals("validTime", StringComparison.OrdinalIgnoreCase));
        }

        private bool IsInterval(FilterExpression expression, FilterTranslationContext context)
        {
            if (expression is not PropertyReference property) return false;
            var reference = Reference(property, context);
            return IsInterval(reference.Set, reference.Path);
        }

        private string? IntervalBoundSql(string set, string path, string alias)
        {
            var isEnd = path.EndsWith(EndBound, StringComparison.Ordinal);
            if (!isEnd && !path.EndsWith(StartBound, StringComparison.Ordinal)) return null;
            if (set == "Observations" && path.StartsWith(DatastreamNavigation, StringComparison.Ordinal)) return DatastreamBoundSql(path[DatastreamNavigation.Length..], alias);
            if (path.Contains('/', StringComparison.Ordinal)) return null;
            if (set == "Observations") return StoredInstantSql($"btrim(split_part({alias}.valid_time, '/', {(isEnd ? 2 : 1)}))");
            return $"(SELECT {BoundAggregate(path)} FROM {tables.EntityTable("Observations")} o WHERE o.datastream_reference_id={alias}.id)";
        }

        // The subquery does not refer to the outer row, so PostgreSQL computes each Datastream's bound once and
        // not again for every Observation.
        private string DatastreamBoundSql(string bound, string alias) =>
            $"((SELECT jsonb_object_agg(datastream.id, datastream.bound) FROM (SELECT o.datastream_reference_id AS id, {BoundAggregate(bound)} AS bound FROM {tables.EntityTable("Observations")} o WHERE o.datastream_reference_id IS NOT NULL GROUP BY o.datastream_reference_id) datastream) ->> {alias}.datastream_reference_id::text)::timestamptz";

        private static string BoundAggregate(string bound) => bound switch
        {
            "phenomenonTime" + StartBound => "min(o.phenomenon_time)",
            "phenomenonTime" + EndBound => "max(COALESCE(o.phenomenon_time_end,o.phenomenon_time))",
            "resultTime" + StartBound => "min(o.result_time)",
            _ => "max(o.result_time)"
        };

        private string IntervalPresenceSql(PropertyReference property, FilterTranslationContext context)
        {
            var interval = Reference(property, context);
            return interval.Path.EndsWith("validTime", StringComparison.OrdinalIgnoreCase)
                ? ResolveReference(property, context)
                : Resolve(interval.Set, interval.Path + StartBound, interval.Alias, 0);
        }

        // Writes accept every form that .NET reads as a time. A stored text that PostgreSQL would refuse
        // gives NULL, so one such row cannot fail the whole query.
        private static string StoredInstantSql(string text) =>
            $"(CASE WHEN {text} ~* '{InstantWithOffset}' THEN {text}::timestamptz WHEN {text} ~* '{InstantWithoutOffset}' THEN {text}::timestamp AT TIME ZONE 'UTC' END)";

        private string TranslateIntervalComparison(BinaryExpression binary, FilterTranslationContext context)
        {
            if (binary.Operator is BinaryOperator.In or BinaryOperator.NotIn && binary.Right is ValueList list)
            {
                var matches = list.Values.Select(value => TranslateIntervalComparison(new(binary.Left, BinaryOperator.Equal, value), context)).ToArray();
                var any = matches.Length == 0 ? "FALSE" : $"({string.Join(" OR ", matches)})";
                return binary.Operator == BinaryOperator.In ? any : $"(NOT {any})";
            }

            if (binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual
                && TryResolveNullIntervalOperand(binary, context) is { } nullInterval)
            {
                return $"({IntervalPresenceSql(nullInterval, context)}) IS {(binary.Operator == BinaryOperator.NotEqual ? "NOT " : string.Empty)}NULL";
            }

            var left = TranslateTimeBounds(binary.Left, context);
            var right = TranslateTimeBounds(binary.Right, context);
            return binary.Operator switch
            {
                BinaryOperator.Equal => EqualBoundsSql(left, right),
                BinaryOperator.NotEqual => $"({left.Start} <> {right.Start} OR {left.End} <> {right.End})",
                BinaryOperator.LessThan => $"({left.End} < {right.Start})",
                BinaryOperator.LessThanOrEqual => $"({left.End} <= {right.Start}{OrEqualBoundsSql(left, right)})",
                BinaryOperator.GreaterThan => $"({left.Start} > {right.End})",
                BinaryOperator.GreaterThanOrEqual => $"({left.Start} >= {right.End}{OrEqualBoundsSql(left, right)})",
                _ => throw IntervalNeedsComparison()
            };
        }

        private PropertyReference? TryResolveNullIntervalOperand(BinaryExpression binary, FilterTranslationContext context) =>
            (binary.Left, binary.Right) switch
            {
                (PropertyReference property, Literal { Type: LiteralType.Null }) when IsInterval(property, context) => property,
                (Literal { Type: LiteralType.Null }, PropertyReference property) when IsInterval(property, context) => property,
                _ => null
            };

        private static string EqualBoundsSql(TimeBounds left, TimeBounds right) =>
            $"({left.Start} = {right.Start} AND {left.End} = {right.End})";

        private static string OrEqualBoundsSql(TimeBounds left, TimeBounds right) =>
            left.IsInstant || right.IsInstant ? string.Empty : " OR " + EqualBoundsSql(left, right);

        private TimeBounds TranslateTimeBounds(FilterExpression expression, FilterTranslationContext context)
        {
            switch (expression)
            {
                case PropertyReference property when IsInterval(property, context):
                    var interval = Reference(property, context);
                    return new(
                        Resolve(interval.Set, interval.Path + StartBound, interval.Alias, 0),
                        Resolve(interval.Set, interval.Path + EndBound, interval.Alias, 0));
                case PropertyReference property when Reference(property, context) is var instant
                    && LeafColumn(instant.Set, instant.Path)?.Type == NpgsqlDbType.TimestampTz:
                    return Instant(ResolveReference(property, context));
                case Literal { Type: LiteralType.Null }:
                    return Instant("NULL::timestamptz");
                case Literal { Type: LiteralType.DateTime, Value: not string } literal:
                    return Instant(TranslateExpression(literal, context));
                case Literal { Value: string text }:
                    return ParseTimeBounds(text);
                case FunctionCall { FunctionName: "NOW" } now:
                    return Instant(TranslateExpression(now, context));
                default:
                    throw IntervalNeedsComparison();
            }
        }

        private TimeBounds ParseTimeBounds(string text)
        {
            var instants = text.Split('/').Select(ParseInstant).ToArray();
            return instants switch
            {
                [var instant] => Instant(AddParameter(instant)),
                [var start, var end] when start <= end => new(AddParameter(start), AddParameter(end)),
                _ => throw new SensorThingsValidationException("Time filter requires an ISO 8601 instant or an ordered interval.")
            };
        }

        private static DateTimeOffset ParseInstant(string text) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
                ? instant
                : throw new SensorThingsValidationException("Time filter requires an ISO 8601 instant or an ordered interval.");

        private static TimeBounds Instant(string sql) => new(sql, sql);

        private static SensorThingsValidationException IntervalNeedsComparison() =>
            new("A time interval can only be compared with a time, a quoted interval, another time property, now() or null.");
    }
}
