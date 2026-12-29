// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const int DynamicJoinKeyBatchSize = 500;

    private readonly record struct DynamicJoinLookupRequest(
        DynamicJoinRightSource Right,
        IReadOnlyCollection<object?> LeftKeyValues,
        int MaxRows);

    private readonly record struct DynamicJoinRightSource
    {
        public required IFeatureReader Reader { get; init; }
        public required int StorageLayerId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required IReadOnlySet<string> HiddenFields { get; init; }
        public required string KeyField { get; init; }
        public required IFilterExpressionService FilterService { get; init; }
    }

    private sealed class DynamicJoinLookup
    {
        private readonly Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>> _rowsByKey;

        private DynamicJoinLookup(
            Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>> rowsByKey)
        {
            _rowsByKey = rowsByKey;
        }

        public bool IsEmpty => _rowsByKey.Count == 0;

        public bool TryGetFirstMatch(object? leftKeyValue, out IReadOnlyDictionary<string, object?> row)
        {
            row = ImmutableDictionary<string, object?>.Empty;
            var normalized = NormalizeJoinKey(leftKeyValue);
            if (normalized is null)
            {
                return false;
            }

            if (_rowsByKey.TryGetValue(normalized, out var matches) && matches.Count > 0)
            {
                row = matches[0];
                return true;
            }

            return false;
        }

        public static DynamicJoinLookup Empty { get; } =
            new(new Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal));

        [RequiresPublishedLayerScope]
        public static async Task<DynamicJoinLookup> BuildAsync(
            DynamicJoinLookupRequest request,
            CancellationToken cancellationToken)
        {
            var distinctKeys = CollectDistinctJoinKeys(request.LeftKeyValues);
            if (distinctKeys.Count == 0)
            {
                return Empty;
            }

            var rowsByKey = new Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal);
            var materialized = 0;

            for (var offset = 0; offset < distinctKeys.Count && materialized < request.MaxRows; offset += DynamicJoinKeyBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = distinctKeys.Skip(offset).Take(DynamicJoinKeyBatchSize).ToArray();
                var sqlFilter = BuildKeyInFilter(request.Right, batch);
                if (sqlFilter is null)
                {
                    continue;
                }

                var query = new FeatureQuery { SqlFilter = sqlFilter, Limit = request.MaxRows };
                var result = await request.Right.Reader
                    .QueryAsync(request.Right.StorageLayerId, query, cancellationToken)
                    .ConfigureAwait(false);
                materialized = IndexJoinedRows(rowsByKey, result.Items, (request.Right, materialized, request.MaxRows));
            }

            return new DynamicJoinLookup(rowsByKey);
        }

        private static List<object> CollectDistinctJoinKeys(IReadOnlyCollection<object?> leftKeyValues)
        {
            var distinctKeys = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in leftKeyValues)
            {
                var normalized = NormalizeJoinKey(value);
                if (normalized is not null && seen.Add(normalized))
                {
                    distinctKeys.Add(value!);
                }
            }

            return distinctKeys;
        }

        private static int IndexJoinedRows(
            Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>> rowsByKey,
            System.Collections.Immutable.ImmutableArray<Feature> items,
            (DynamicJoinRightSource Right, int Materialized, int MaxRows) state)
        {
            var (right, materialized, maxRows) = state;
            foreach (var feature in items)
            {
                if (feature.Attributes is null)
                {
                    continue;
                }

                if (!feature.Attributes.TryGetValue(right.KeyField, out var keyValue))
                {
                    TryGetAttributeCaseInsensitive(feature.Attributes, right.KeyField, out keyValue);
                }

                var normalized = NormalizeJoinKey(keyValue);
                if (normalized is null)
                {
                    continue;
                }

                var attributes = FilterPublicAttributes(feature.Attributes, right.HiddenFields);
                if (!rowsByKey.TryGetValue(normalized, out var list))
                {
                    list = new List<IReadOnlyDictionary<string, object?>>();
                    rowsByKey[normalized] = list;
                }

                ((List<IReadOnlyDictionary<string, object?>>)list).Add(attributes);
                if (++materialized >= maxRows)
                {
                    break;
                }
            }

            return materialized;
        }

        private static Dictionary<string, object?> FilterPublicAttributes(
            ImmutableDictionary<string, object?> source,
            IReadOnlySet<string> hiddenFields)
        {
            var attributes = new Dictionary<string, object?>(source.Count, StringComparer.Ordinal);
            foreach (var kvp in source)
            {
                // Publisher-hidden right-side fields never reach the joined output.
                if (IsPublicAttribute(kvp.Key, hiddenFields))
                {
                    attributes[kvp.Key] = kvp.Value;
                }
            }

            return attributes;
        }

        private static SqlFragment? BuildKeyInFilter(DynamicJoinRightSource right, object[] keys)
        {
            var fieldType = right.Resource.SchemaFields
                .FirstOrDefault(field => string.Equals(field.Name, right.KeyField, StringComparison.OrdinalIgnoreCase))
                ?.Type;
            var literals = new List<FilterExpression>(keys.Length);
            foreach (var key in keys)
            {
                if (ToJoinKeyLiteral(key, fieldType) is { } literal)
                {
                    literals.Add(literal);
                }
            }

            if (literals.Count == 0)
            {
                return null;
            }

            var expression = new BinaryExpression(
                new PropertyReference(right.KeyField),
                BinaryOperator.In,
                new ValueList(literals));
            var translated = right.FilterService.Translate(expression, right.Resource);
            return translated.IsSuccess ? translated.SqlFilter : null;
        }

        private static Literal? ToJoinKeyLiteral(object rawKey, MetadataV2FieldType? targetType)
        {
            var value = rawKey is System.Text.Json.JsonElement element ? ConvertJoinKeyJsonElement(element) : rawKey;
            if (value is null)
            {
                return null;
            }

            return targetType switch
            {
                MetadataV2FieldType.String => new Literal(Convert.ToString(value, CultureInfo.InvariantCulture)!, LiteralType.Text),
                MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => TryToLongKey(value) is { } integer
                    ? new Literal(integer, LiteralType.Number)
                    : null,
                MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.Decimal => TryToDecimalKey(value) is { } number
                    ? new Literal(number, LiteralType.Number)
                    : null,
                MetadataV2FieldType.Boolean => value is bool b ? new Literal(b, LiteralType.Boolean)
                    : bool.TryParse(value.ToString(), out var parsedBool) ? new Literal(parsedBool, LiteralType.Boolean) : null,
                _ => value switch
                {
                    bool b => new Literal(b, LiteralType.Boolean),
                    byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                        => new Literal(Convert.ToDecimal(value, CultureInfo.InvariantCulture), LiteralType.Number),
                    _ => new Literal(Convert.ToString(value, CultureInfo.InvariantCulture)!, LiteralType.Text)
                }
            };
        }

        private static long? TryToLongKey(object value)
            => value switch
            {
                byte or sbyte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                ulong u when u <= long.MaxValue => (long)u,
                decimal d when d == decimal.Truncate(d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
                double d when double.IsFinite(d) && double.IsInteger(d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
                float f when float.IsFinite(f) && float.IsInteger(f) && f is >= long.MinValue and <= long.MaxValue => (long)f,
                string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };

        private static decimal? TryToDecimalKey(object value)
            => value switch
            {
                byte or sbyte or short or ushort or int or uint or long or ulong or decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                double d when double.IsFinite(d) => Convert.ToDecimal(d, CultureInfo.InvariantCulture),
                float f when float.IsFinite(f) => Convert.ToDecimal(f, CultureInfo.InvariantCulture),
                string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };
    }

    // Numeric join keys are compared by invariant decimal form so an integer matches a long or decimal.
    private static string? NormalizeJoinKey(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return s.Length == 0 ? null : "s:" + s;
            case bool b:
                return "b:" + (b ? "1" : "0");
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                return "n:" + Convert.ToInt64(value, CultureInfo.InvariantCulture)
                    .ToString(CultureInfo.InvariantCulture);
            case float or double or decimal:
                {
                    var d = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    // Integral decimals normalize to the same form as integer keys so 1 == 1.0.
                    return d == decimal.Truncate(d)
                        ? "n:" + ((long)d).ToString(CultureInfo.InvariantCulture)
                        : "d:" + d.ToString(CultureInfo.InvariantCulture);
                }
            case System.Text.Json.JsonElement element:
                return NormalizeJoinKey(ConvertJoinKeyJsonElement(element));
            default:
                {
                    var text = value.ToString();
                    return string.IsNullOrEmpty(text) ? null : "s:" + text;
                }
        }
    }

    private static object? ConvertJoinKeyJsonElement(System.Text.Json.JsonElement element)
        => element.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => element.GetString(),
            System.Text.Json.JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            _ => null,
        };

    private static bool IsPublicAttribute(string attributeName, IReadOnlySet<string> hiddenFields)
        => !FeatureAttributeVisibility.IsInternalAttribute(attributeName) && !hiddenFields.Contains(attributeName);

    private static bool TryGetAttributeCaseInsensitive(
        IReadOnlyDictionary<string, object?> attributes,
        string field,
        out object? value)
    {
        foreach (var kvp in attributes.Where(kvp => string.Equals(kvp.Key, field, StringComparison.OrdinalIgnoreCase)))
        {
            value = kvp.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static Dictionary<string, object?>? ApplyDynamicJoinAttributes(
        IReadOnlyDictionary<string, object?> leftAttributes,
        string leftKeyField,
        DynamicLayerJoinDefinition join,
        DynamicJoinLookup lookup)
    {
        var merged = new Dictionary<string, object?>(leftAttributes.Count, StringComparer.Ordinal);
        foreach (var kvp in leftAttributes)
        {
            merged[kvp.Key] = kvp.Value;
        }

        if (!leftAttributes.TryGetValue(leftKeyField, out var keyValue))
        {
            TryGetAttributeCaseInsensitive(leftAttributes, leftKeyField, out keyValue);
        }

        if (lookup.TryGetFirstMatch(keyValue, out var rightRow))
        {
            foreach (var kvp in rightRow)
            {
                merged[$"{join.RightQualifier}.{kvp.Key}"] = kvp.Value;
            }

            return merged;
        }

        return join.JoinType == DynamicLayerJoinType.Inner ? null : merged;
    }
}
