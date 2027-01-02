// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Query;

namespace Honua.Core.Features.Federation.Services;

// Local refinement is deterministic and does no I/O; attribute filters and exact spatial relationships are not applied here.
internal static class FederationLocalRefinement
{
    public static ImmutableArray<Feature> ApplyTemporalFilter(ImmutableArray<Feature> features, in TemporalFilter filter)
    {
        var start = filter.Start;
        var end = filter.End;
        var startProp = filter.PropertyName;
        var endProp = filter.EndPropertyName;

        var builder = ImmutableArray.CreateBuilder<Feature>(features.Length);
        foreach (var feature in features)
        {
            if (!TryGetTimestamp(feature, startProp, out var rowStart))
            {
                builder.AddRange(MatchUndated(feature, filter));
                continue;
            }

            var rowEnd = rowStart;
            if (!string.IsNullOrEmpty(endProp) && TryGetTimestamp(feature, endProp!, out var parsedEnd))
            {
                rowEnd = parsedEnd;
            }

            // Interval-intersection: [rowStart, rowEnd] overlaps [start, end].
            if (end is { } e && rowStart > e)
            {
                continue;
            }

            if (start is { } s && rowEnd < s)
            {
                continue;
            }

            builder.Add(feature);
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<Feature> MatchUndated(Feature feature, in TemporalFilter filter)
        => filter.IncludeUndated && !EndsBefore(feature, filter) ? [feature] : [];

    private static bool EndsBefore(Feature feature, in TemporalFilter filter)
        => !string.IsNullOrEmpty(filter.EndPropertyName) && filter.Start is { } start
            && TryGetTimestamp(feature, filter.EndPropertyName, out var rowEnd) && rowEnd < start;

    public static ImmutableArray<Feature> ApplyOrderBy(ImmutableArray<Feature> features, ImmutableArray<OrderByClause> orderBy)
    {
        if (orderBy.IsDefaultOrEmpty || features.Length <= 1)
        {
            return features;
        }

        return [.. RequestedSort.Apply(features, orderBy.Select(ToSortTerm))];

        static SortTerm<Feature> ToSortTerm(OrderByClause clause)
            => new(
                clause.Field,
                feature => GetValue(feature, clause.Field),
                new FederationValueComparer(clause.NullOrdering, clause.Ascending))
            { Descending = !clause.Ascending };
    }

    public static ImmutableArray<Feature> ApplyPaging(ImmutableArray<Feature> features, int? offset, int? limit)
    {
        var skip = offset is > 0 ? offset.Value : 0;
        if (skip == 0 && limit is null)
        {
            return features;
        }

        if (skip >= features.Length)
        {
            return ImmutableArray<Feature>.Empty;
        }

        var remaining = features.Length - skip;
        var take = limit is { } l && l < remaining ? l : remaining;
        if (take <= 0)
        {
            return ImmutableArray<Feature>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<Feature>(take);
        for (var i = skip; i < skip + take; i++)
        {
            builder.Add(features[i]);
        }

        return builder.MoveToImmutable();
    }

    private static object? GetValue(in Feature feature, string field) =>
        feature.Attributes.TryGetValue(field, out var value) ? value : null;

    internal static int CompareValues(
        object? left,
        object? right,
        NullOrdering nullOrdering,
        bool ascending) =>
        new FederationValueComparer(nullOrdering, ascending).Compare(left, right);

    internal static int CompareTextByCodePoint(
        object? left,
        object? right,
        OrderByClause clause)
    {
        var comparer = new FederationValueComparer(clause.NullOrdering, clause.Ascending);
        return comparer.CompareNulls(left, right)
               ?? string.CompareOrdinal(
                   Convert.ToString(left, CultureInfo.InvariantCulture),
                   Convert.ToString(right, CultureInfo.InvariantCulture));
    }

    private static bool TryGetTimestamp(in Feature feature, string field, out DateTimeOffset value)
    {
        value = default;
        if (!feature.Attributes.TryGetValue(field, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case DateTimeOffset dto:
                value = dto;
                return true;
            case DateTime dt:
                value = new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt);
                return true;
            case string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private sealed class FederationValueComparer(NullOrdering nullOrdering, bool ascending) : IComparer<object?>
    {
        public int Compare(object? x, object? y)
        {
            if (CompareNulls(x, y) is { } nullResult)
            {
                return nullResult;
            }

            if (TryCompareNumbers(x!, y!) is { } numericResult)
            {
                return numericResult;
            }

            if (TryAsDateTimeOffset(x!, out var tx) && TryAsDateTimeOffset(y!, out var ty))
            {
                return tx.CompareTo(ty);
            }

            return string.CompareOrdinal(
                Convert.ToString(x, CultureInfo.InvariantCulture),
                Convert.ToString(y, CultureInfo.InvariantCulture));
        }

        internal int? CompareNulls(object? x, object? y)
            => (x, y) switch
            {
                (null, null) => 0,
                (null, _) => NullSortValue(),
                (_, null) => -NullSortValue(),
                _ => null,
            };

        // A descending sort inverts this comparer's result, so the value we
        // return for a null operand must pre-compensate for that flip to land nulls in the
        // intended final position.
        private int NullSortValue()
        {
            // Final placement we want for a null vs a non-null value.
            var nullsFirstInFinalOrder = nullOrdering switch
            {
                NullOrdering.NullsFirst => true,
                NullOrdering.NullsLast => false,
                // PostgreSQL-style default: nulls last when ascending, nulls first when descending.
                _ => !ascending,
            };

            // Ascending uses the result as-is; descending inverts it.
            return ascending
                ? (nullsFirstInFinalOrder ? -1 : 1)
                : (nullsFirstInFinalOrder ? 1 : -1);
        }

        private static int? TryCompareNumbers(object x, object y)
        {
            if (TryAsExactDecimal(x) is { } dx)
            {
                if (TryAsExactDecimal(y) is { } dy)
                {
                    return dx.CompareTo(dy);
                }

                return TryAsFloatingPoint(y) is { } fy ? -CompareDoubleAndDecimal(fy, dx) : null;
            }

            if (TryAsFloatingPoint(x) is { } fx)
            {
                if (TryAsFloatingPoint(y) is { } fy)
                {
                    return fx.CompareTo(fy);
                }

                return TryAsExactDecimal(y) is { } dy ? CompareDoubleAndDecimal(fx, dy) : null;
            }

            return null;
        }

        private static decimal? TryAsExactDecimal(object value)
            => value switch
            {
                sbyte v => v,
                byte v => v,
                short v => v,
                ushort v => v,
                int v => v,
                uint v => v,
                long v => v,
                ulong v => v,
                decimal v => v,
                _ => null,
            };

        private static double? TryAsFloatingPoint(object value)
            => value switch
            {
                float v => v,
                double v => v,
                _ => null,
            };

        private static int CompareDoubleAndDecimal(double floating, decimal exact)
        {
            if (double.IsNaN(floating) || double.IsNegativeInfinity(floating))
            {
                return -1;
            }

            if (double.IsPositiveInfinity(floating))
            {
                return 1;
            }

            if (floating == 0d)
            {
                return 0m.CompareTo(exact);
            }

            var floatSign = floating < 0d ? -1 : 1;
            var exactSign = decimal.Compare(exact, 0m);
            if (floatSign != exactSign)
            {
                return floatSign.CompareTo(exactSign);
            }

            return floatSign * ComparePositiveMagnitudes(Math.Abs(floating), Math.Abs(exact));
        }

        private static int ComparePositiveMagnitudes(double magnitude, decimal exactMagnitude)
        {
            var bits = (ulong)BitConverter.DoubleToInt64Bits(magnitude);
            var rawExp = (int)((bits >> 52) & 0x7FFUL);
            var significand = bits & 0x000F_FFFF_FFFF_FFFFUL;
            var exp = rawExp == 0 ? -1074 : rawExp - 1075;
            if (rawExp != 0)
            {
                significand |= 0x0010_0000_0000_0000UL;
            }

            if (exp > 96)
            {
                return 1;
            }

            if (exp < -147)
            {
                return -1;
            }

            var parts = decimal.GetBits(exactMagnitude);
            var scale = (parts[3] >> 16) & 0x7F;
            var exactUnscaled = ((BigInteger)(uint)parts[2] << 64)
                | ((BigInteger)(uint)parts[1] << 32)
                | (uint)parts[0];
            var tenPow = BigInteger.Pow(10, scale);
            var left = exp >= 0
                ? (new BigInteger(significand) << exp) * tenPow
                : new BigInteger(significand) * tenPow;
            var right = exp >= 0 ? exactUnscaled : exactUnscaled << -exp;
            return left.CompareTo(right);
        }

        private static bool TryAsDateTimeOffset(object value, out DateTimeOffset result)
        {
            switch (value)
            {
                case DateTimeOffset dto:
                    result = dto;
                    return true;
                case DateTime dt:
                    result = new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt);
                    return true;
                default:
                    result = default;
                    return false;
            }
        }
    }
}
