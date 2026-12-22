// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal readonly record struct AppendRequestOptions(
        bool RollbackOnFailure,
        bool Upsert,
        string? UpsertMatchingField);

    private static readonly string[] UnsupportedAppendControlNames =
    [
        "fieldMappings",
        "appendUploadId",
        "appendItemId",
        "skipUpdates",
        "useGlobalIds"
    ];

    internal static bool TryReadAppendOptions(
        IReadOnlyDictionary<string, StringValues> values,
        out AppendRequestOptions options,
        out string? error)
    {
        options = default;
        if (!TryParseBoolValue(values, "rollbackOnFailure", true, out var rollbackOnFailure, out error) ||
            !TryParseBoolValue(values, "upsert", false, out var upsert, out error))
        {
            return false;
        }

        var matchingField = GetValueString(values, "upsertMatchingField");
        options = new AppendRequestOptions(
            rollbackOnFailure,
            upsert,
            string.IsNullOrWhiteSpace(matchingField) ? null : matchingField);
        return true;
    }

    internal static string? FindUnsupportedAppendControl(IReadOnlyDictionary<string, StringValues> values)
    {
        foreach (var pair in values)
        {
            string? canonical = null;
            foreach (var name in UnsupportedAppendControlNames)
            {
                if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    canonical = name;
                    break;
                }
            }

            if (canonical is null || StringValues.IsNullOrEmpty(pair.Value))
            {
                continue;
            }

            var text = pair.Value.ToString();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (canonical is "skipUpdates" or "useGlobalIds" && IsExplicitAppendFalse(text))
            {
                continue;
            }

            return canonical;
        }

        return null;
    }

    internal static bool IsAppendMatchField(MetadataV2Object resource, string fieldName)
        => resource.SchemaFields.Any(field => !field.Hidden && field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

    internal static Task<(Dictionary<string, long>? Matches, string? Error)> LoadAppendUpsertMatchesAsync(
        IFeatureReader featureReader,
        IFilterExpressionService filterService,
        MetadataV2Object resource,
        int storageLayerId,
        IReadOnlyList<GeoServicesFeature> features,
        string matchingField,
        CancellationToken cancellationToken)
        => LoadAppendUpsertMatchesAsync(
            featureReader,
            filterService,
            resource,
            storageLayerId,
            features,
            matchingField,
            versionContext: null,
            cancellationToken);

    // Upsert object-id matches are read inside the named branch version so they are never taken from DEFAULT.
    internal static async Task<(Dictionary<string, long>? Matches, string? Error)> LoadAppendUpsertMatchesAsync(
        IFeatureReader featureReader,
        IFilterExpressionService filterService,
        MetadataV2Object resource,
        int storageLayerId,
        IReadOnlyList<GeoServicesFeature> features,
        string matchingField,
        VersionContext? versionContext,
        CancellationToken cancellationToken)
    {
        var field = resource.SchemaFields.FirstOrDefault(candidate =>
            !candidate.Hidden && candidate.Name.Equals(matchingField, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return (null, $"Field '{matchingField}' does not exist on the layer.");
        }

        var (keys, refusal) = CollectAppendMatchKeys(features, field);
        if (refusal is not null)
        {
            return (null, $"upsertMatchingField '{field.Name}' {refusal}");
        }

        var matches = new Dictionary<string, long>(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            return (matches, null);
        }

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var lookup = new AppendKeyLookup(featureReader, filterService, field)
        {
            Resource = resource,
            StorageLayerId = storageLayerId,
            VersionContext = versionContext is { IsDefault: false } ? versionContext : null,
        };
        foreach (var batch in keys.Chunk(AppendKeyLookup.BatchSize))
        {
            var (keyQuery, translationError) = lookup.QueryFor(batch);
            if (translationError is not null)
            {
                return (null, translationError);
            }

            if (keyQuery is not { } query)
            {
                continue;
            }

            var pageOffset = 0;
            while (true)
            {
                QueryResult<Feature> page;
                try
                {
                    page = await featureReader.QueryAsync(
                        storageLayerId,
                        pageOffset == 0 ? query : query with { Offset = pageOffset },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Honua.Core.Exceptions.MaskedFieldReferenceException)
                {
                    return (null, $"Field '{matchingField}' does not exist on the layer.");
                }
                if (page.Items.IsDefaultOrEmpty)
                {
                    break;
                }

                foreach (var stored in page.Items)
                {
                    if (!TryGetAppendAttribute(stored.Attributes, field.Name, out var storedRaw))
                    {
                        continue;
                    }

                    var storedKey = NormalizeAppendMatchKey(storedRaw, field.Type);
                    if (storedKey is null)
                    {
                        continue;
                    }

                    var objectId = GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(stored, objectIdFieldName);
                    if (matches.TryGetValue(storedKey, out var existing) && existing != objectId)
                    {
                        return (null, $"upsertMatchingField '{field.Name}' matches more than one feature for the value '{storedKey}'. Remove the duplicate features or choose a unique field.");
                    }

                    matches[storedKey] = objectId;
                }

                if (!page.HasMoreResults)
                {
                    break;
                }

                var nextOffset = pageOffset + page.Items.Length;
                if (nextOffset <= pageOffset)
                {
                    break;
                }

                pageOffset = nextOffset;
            }
        }

        return await lookup.IsStoredBeyondTheCallersViewAsync([.. keys.Where(key => !matches.ContainsKey(key))], cancellationToken).ConfigureAwait(false)
            ? (null, $"upsertMatchingField '{field.Name}' has a value that a feature unavailable through this layer already uses. Send a different value.")
            : (matches, null);
    }

    private sealed record AppendKeyLookup(IFeatureReader Reader, IFilterExpressionService Filters, MetadataV2Field Field)
    {
        internal const int BatchSize = 500;
        private static readonly SqlFragment EveryRow = new("1 = 1", []);

        internal required MetadataV2Object Resource { get; init; }

        internal required int StorageLayerId { get; init; }

        internal required VersionContext? VersionContext { get; init; }

        internal (FeatureQuery? Query, string? Error) QueryFor(IReadOnlyList<string> keys)
        {
            var literals = new List<FilterExpression>(keys.Count);
            foreach (var key in keys)
            {
                if (TryCreateAppendMatchLiteral(Field.Type, key, out var literal))
                {
                    literals.Add(literal);
                }
            }

            if (literals.Count == 0)
            {
                return (null, null);
            }

            var translation = Filters.Translate(
                new BinaryExpression(new PropertyReference(Field.Name), BinaryOperator.In, new ValueList(literals)),
                Resource.WithoutHiddenSchemaFields());
            return translation.IsSuccess && translation.SqlFilter is { } filter
                ? (new FeatureQuery { SqlFilter = filter, VersionContext = VersionContext }, null)
                : (null, translation.ErrorMessage ?? "upsertMatchingField could not be queried.");
        }

        // The layer filter and row security decide which rows the caller may update, but a key is unique among
        // all stored rows. Setting the enforced filter here keeps the store from adding those two.
        internal async Task<bool> IsStoredBeyondTheCallersViewAsync(IReadOnlyList<string> unmatchedKeys, CancellationToken cancellationToken)
        {
            foreach (var batch in unmatchedKeys.Chunk(BatchSize))
            {
                if (QueryFor(batch).Query is { } query &&
                    (await Reader.QueryAsync(StorageLayerId, query with { EnforcedSqlFilter = EveryRow, Limit = 1 }, cancellationToken)
                        .ConfigureAwait(false)).Items is { IsDefaultOrEmpty: false })
                {
                    return true;
                }
            }

            return false;
        }
    }

    // A key sent twice would be inserted twice when it is new, or applied twice when it exists.
    // A rounded key would miss its row here and then be stored as that row's key.
    private static (List<string> Keys, string? Refusal) CollectAppendMatchKeys(
        IReadOnlyList<GeoServicesFeature> features, MetadataV2Field field)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var feature in features)
        {
            if (TryGetAppendAttribute(feature.Attributes, field.Name, out var raw)
                && NormalizeAppendMatchKey(raw, field.Type) is { } key)
            {
                if (!seen.Add(key))
                {
                    return (keys, $"repeats the value '{key}' more than once in this batch. Send each key once.");
                }

                if (IsRoundedIntegerKey(key, field.Type))
                {
                    return (keys, $"has the value '{key}', which is not a whole number. Send whole numbers.");
                }

                keys.Add(key);
            }
        }

        return (keys, null);
    }

    internal static AppendPartition PartitionAppendFeatures(
        IReadOnlyList<GeoServicesFeature> features,
        IReadOnlyDictionary<string, long> existingObjectIdByKey,
        AppendMatchField matchingField)
    {
        var addPositions = new List<int>();
        var updatePositions = new List<int>();
        var updates = new List<GeoServicesFeature>();
        for (var position = 0; position < features.Count; position++)
        {
            var feature = features[position];
            var key = TryGetAppendAttribute(feature.Attributes, matchingField.Name, out var raw)
                ? NormalizeAppendMatchKey(raw, matchingField.Type)
                : null;
            if (key is not null)
            {
                KeepExactIntegerKey(feature.Attributes, matchingField, key);
            }

            if (key is not null && existingObjectIdByKey.TryGetValue(key, out var objectId))
            {
                updatePositions.Add(position);
                updates.Add(StampAppendObjectId(feature, matchingField.ObjectIdFieldName, objectId));
                continue;
            }

            addPositions.Add(position);
        }

        return new AppendPartition([.. addPositions.Select(position => features[position])], [.. updates])
        {
            AddPositions = [.. addPositions],
            UpdatePositions = [.. updatePositions],
        };
    }

    // Reports each refused feature by its position in the submitted batch, so a client can see why it failed.
    internal static AppendResponse CreateAppendResponse(ApplyEditsResponse edits, AppendPartition partition)
    {
        var errors = Failures(edits.AddResults, partition.AddPositions)
            .Concat(Failures(edits.UpdateResults, partition.UpdatePositions))
            .OrderBy(static error => error.Index)
            .ToList();
        var attempted = (edits.AddResults?.Length ?? 0) + (edits.UpdateResults?.Length ?? 0);
        return new AppendResponse
        {
            Success = edits.Success,
            NumFeaturesAppended = attempted - errors.Count,
            NumFeaturesFailed = errors.Count,
            Errors = errors.Count == 0 ? null : errors,
        };
    }

    private static IEnumerable<AppendFeatureError> Failures(IReadOnlyList<EditResult>? results, int[] positions)
        => (results ?? [])
            .Select((result, order) => (result, order))
            .Where(static entry => !entry.result.Success)
            .Select(entry => new AppendFeatureError
            {
                Index = entry.order < positions.Length ? positions[entry.order] : entry.order,
                ObjectId = entry.result.ObjectId,
                Code = entry.result.Error?.Code ?? 0,
                Description = entry.result.Error?.Description ?? "The feature was not applied.",
            });

    internal static ApplyEditsRequest CreateAppendApplyEditsRequest(
        GeoServicesFeature[] adds,
        GeoServicesFeature[] updates,
        bool rollbackOnFailure,
        string? gdbVersion = null)
        => new()
        {
            Adds = updates.Length == 0 || adds.Length > 0 ? adds : null,
            Updates = updates.Length > 0 ? updates : null,
            RollbackOnFailure = rollbackOnFailure,
            RollbackOnFailureExplicitlySet = true,
            GdbVersion = gdbVersion
        };

    private static GeoServicesFeature StampAppendObjectId(
        GeoServicesFeature feature,
        string objectIdFieldName,
        long objectId)
    {
        var attributes = new Dictionary<string, object?>(feature.Attributes, StringComparer.Ordinal);
        string? existingKey = null;
        foreach (var key in attributes.Keys)
        {
            if (string.Equals(key, objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            {
                existingKey = key;
                break;
            }
        }

        if (existingKey is not null && !string.Equals(existingKey, objectIdFieldName, StringComparison.Ordinal))
        {
            attributes.Remove(existingKey);
        }

        attributes[objectIdFieldName] = objectId;
        return new GeoServicesFeature
        {
            Attributes = attributes,
            Geometry = feature.Geometry,
            Centroid = feature.Centroid,
            IncludeGeometry = feature.IncludeGeometry,
            ClearGeometry = feature.ClearGeometry,
            ReplaceAttributes = feature.ReplaceAttributes,
            InheritedNonEditableAttributes = feature.InheritedNonEditableAttributes
        };
    }

    private static bool TryGetAppendAttribute(
        IReadOnlyDictionary<string, object?> attributes,
        string fieldName,
        out object? value)
    {
        if (attributes.TryGetValue(fieldName, out value))
        {
            return true;
        }

        foreach (var pair in attributes)
        {
            if (string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    // GeoServices clients send a boolean as true/false or 1/0, as JSON or as text; all spell the same key.
    private static string? NormalizeBooleanMatchKey(object value)
    {
        var text = value is JsonElement element ? element.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.String => element.GetString(),
            _ => element.GetRawText(),
        } : Convert.ToString(value, CultureInfo.InvariantCulture);
        return text?.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => "true",
            "false" or "0" => "false",
            _ => text,
        };
    }

    private static string? NormalizeAppendMatchKey(object? value, MetadataV2FieldType fieldType)
    {
        if (value is null)
        {
            return null;
        }

        if (fieldType == MetadataV2FieldType.Decimal)
        {
            return NormalizeDecimalMatchKey(value);
        }

        if (fieldType is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger)
        {
            return NormalizeIntegerMatchKey(value);
        }

        if (fieldType is MetadataV2FieldType.Float or MetadataV2FieldType.Double)
        {
            return NormalizeFloatingMatchKey(value);
        }

        if (fieldType == MetadataV2FieldType.Boolean)
        {
            return NormalizeBooleanMatchKey(value);
        }

        if (fieldType is MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.TimestampOffset)
        {
            return GeoServicesFieldConventions.TryConvertTemporalValue(value, fieldType, out var converted) &&
                converted is not null
                ? Convert.ToString(converted, CultureInfo.InvariantCulture)
                : null;
        }

        return NormalizeUntypedAppendMatchKey(value);
    }

    private static string? NormalizeUntypedAppendMatchKey(object value)
    {
        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => element.TryGetInt64(out var integer)
                    ? integer.ToString(CultureInfo.InvariantCulture)
                    : element.GetRawText(),
                _ => element.GetRawText()
            };
        }

        return value switch
        {
            string text => text,
            bool flag => flag ? "true" : "false",
            byte or sbyte or short or ushort or int or uint or long =>
                Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            ulong unsigned when unsigned <= long.MaxValue =>
                unsigned.ToString(CultureInfo.InvariantCulture),
            float number when float.IsFinite(number) => number.ToString("G9", CultureInfo.InvariantCulture),
            double number when double.IsFinite(number) => number.ToString("G17", CultureInfo.InvariantCulture),
            decimal number => number.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }

    // Exact decimals match by value whatever their scale (12.5 and 12.50 are one key), never through a
    // floating-point conversion that could merge distinct values.
    private static string? NormalizeDecimalMatchKey(object value)
    {
        // Numbers go through the exact formatter, which refuses values a decimal would round.
        var text = value switch
        {
            string stored => stored,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => ExactAttributeValues.FormatDecimalNumber(value)
        };
        if (TryParseExactDecimal(text) is not { } key)
        {
            return null;
        }

        var digits = key.ToString(CultureInfo.InvariantCulture);
        return digits.Contains('.', StringComparison.Ordinal) ? digits.TrimEnd('0').TrimEnd('.') : digits;
    }

    private static decimal? TryParseExactDecimal(string? text)
    {
        if (text is null)
        {
            return null;
        }

        try
        {
            return ExactAttributeValues.ParseDecimal(text);
        }
        catch (Exception exception) when (exception is ArgumentException or ExactValueRangeException)
        {
            return null;
        }
    }

    private static Literal? CreateDecimalMatchLiteral(string key)
        => decimal.TryParse(key, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var number)
            ? new Literal(number, LiteralType.Number)
            : null;

    private static bool TryCreateAppendMatchLiteral(MetadataV2FieldType type, string key, out Literal literal)
    {
        switch (type)
        {
            case MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger:
                if (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                {
                    literal = null!;
                    return false;
                }

                literal = new Literal(integer, LiteralType.Number);
                return true;
            case MetadataV2FieldType.Float or MetadataV2FieldType.Double:
                if (!double.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    !double.IsFinite(number))
                {
                    literal = null!;
                    return false;
                }

                literal = new Literal(number, LiteralType.Number);
                return true;
            case MetadataV2FieldType.Boolean:
                if (!bool.TryParse(key, out var flag))
                {
                    literal = null!;
                    return false;
                }

                literal = new Literal(flag, LiteralType.Boolean);
                return true;
            case MetadataV2FieldType.Decimal:
                literal = CreateDecimalMatchLiteral(key)!;
                return literal is not null;
            case MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset:
                if (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
                {
                    literal = null!;
                    return false;
                }

                try
                {
                    literal = new Literal(DateTimeOffset.FromUnixTimeMilliseconds(epoch), LiteralType.DateTime);
                }
                catch (ArgumentOutOfRangeException)
                {
                    literal = null!;
                    return false;
                }

                return true;
            case MetadataV2FieldType.Date:
                if (!DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    literal = null!;
                    return false;
                }

                literal = new Literal(date, LiteralType.Date);
                return true;
            default:
                literal = new Literal(key, LiteralType.Text);
                return true;
        }
    }

    private static bool IsExplicitAppendFalse(string text)
    {
        if (bool.TryParse(text, out var flag))
        {
            return !flag;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) && numeric == 0;
    }
}
