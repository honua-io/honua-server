// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal readonly record struct AppendRequestOptions(
        bool RollbackOnFailure,
        bool Upsert,
        string? UpsertMatchingField)
    {
        public bool SkipInserts { get; init; }
    }

    private static readonly string[] UnsupportedAppendControlNames =
    [
        "fieldMappings",
        "appendUploadId",
        "appendItemId",
        "skipUpdates",
        "updateGeometry",
        "appendFields",
        "truncateExisting",
        "skipInserts",
        "useGlobalIds"
    ];

    internal static bool TryReadAppendOptions(
        IReadOnlyDictionary<string, StringValues> values,
        out AppendRequestOptions options,
        out string? error)
    {
        options = default;
        if (!TryParseBoolValue(values, "rollbackOnFailure", true, out var rollbackOnFailure, out error) ||
            !TryParseBoolValue(values, "upsert", false, out var upsert, out error) ||
            !TryParseBoolValue(values, "skipInserts", false, out var skipInserts, out error))
        {
            return false;
        }

        var matchingField = GetValueString(values, "upsertMatchingField");
        options = new AppendRequestOptions(
            rollbackOnFailure,
            upsert,
            string.IsNullOrWhiteSpace(matchingField) ? null : matchingField)
        {
            SkipInserts = skipInserts
        };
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

            if (IsAppendControlDefaultNoOp(canonical, text))
            {
                continue;
            }

            return canonical;
        }

        return null;
    }

    private static bool IsAppendControlDefaultNoOp(string canonical, string text)
        => (canonical is "skipUpdates" or "skipInserts" or "useGlobalIds" or "truncateExisting"
            && IsExplicitAppendFalse(text))
           || (canonical == "updateGeometry" && IsExplicitAppendTrue(text));

    internal static bool IsAppendMatchField(MetadataV2Object resource, string fieldName)
        => resource.SchemaFields.Any(field => !field.Hidden && field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

    [RequiresPublishedLayerScope]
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
    [RequiresPublishedLayerScope]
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

            List<(string Key, Feature Row)> storedRows;
            try
            {
                storedRows = await lookup.ReadRowsAsync(query, cancellationToken).ConfigureAwait(false);
            }
            catch (Honua.Core.Exceptions.MaskedFieldReferenceException)
            {
                return (null, $"Field '{matchingField}' does not exist on the layer.");
            }

            foreach (var (storedKey, stored) in storedRows)
            {
                var objectId = GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(stored, objectIdFieldName);
                if (matches.TryGetValue(storedKey, out var existing) && existing != objectId)
                {
                    return (null, $"upsertMatchingField '{field.Name}' matches more than one feature for the value '{storedKey}'. Remove the duplicate features or choose a unique field.");
                }

                matches[storedKey] = objectId;
            }
        }

        return (matches, null);
    }

    private static AppendMatchField MatchFieldOf(MetadataV2Object resource, string name)
        => new(name, resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Type ?? MetadataV2FieldType.String)
        {
            ObjectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource),
        };

    internal sealed record AppendUpsertTarget(MetadataV2Object Resource, int StorageLayerId, VersionContext? VersionContext)
    {
        internal required IReadOnlyList<GeoServicesFeature> Features { get; init; }

        internal required string MatchingField { get; init; }

        internal required MetadataV2Object UnmaskedResource { get; init; }
    }

    // A row added between the two lookups looks like a row outside the layer. Looking again tells them apart.
    [RequiresPublishedLayerScope]
    internal static async Task<(AppendUpsertMatches? Found, string? Error)> ResolveAppendUpsertMatchesAsync(
        HttpContext context, AppendUpsertTarget target, CancellationToken cancellationToken)
    {
        var (found, _) = await LookUpAppendKeysAsync(context, target, cancellationToken).ConfigureAwait(false);
        return found is null
            ? await LookUpAppendKeysAsync(context, target, cancellationToken).ConfigureAwait(false)
            : (found, null);
    }

    [RequiresPublishedLayerScope]
    private static async Task<(AppendUpsertMatches? Found, string? Error)> LookUpAppendKeysAsync(
        HttpContext context, AppendUpsertTarget target, CancellationToken cancellationToken)
    {
        var reader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var filters = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var (matches, error) = await LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            target.Resource,
            target.StorageLayerId,
            target.Features,
            target.MatchingField,
            target.VersionContext,
            cancellationToken).ConfigureAwait(false);
        if (matches is null)
        {
            return (null, error);
        }

        var field = target.Resource.SchemaFields.First(candidate =>
            !candidate.Hidden && candidate.Name.Equals(target.MatchingField, StringComparison.OrdinalIgnoreCase));
        var lookup = new AppendKeyLookup(reader, filters, field)
        {
            Resource = target.Resource,
            StorageLayerId = target.StorageLayerId,
            VersionContext = target.VersionContext is { IsDefault: false } version ? version : null,
        };
        var unmatched = CollectAppendMatchKeys(target.Features, field).Keys.Where(key => !matches.ContainsKey(key)).ToArray();
        var resourceFilter = unmatched.Length > 0
            ? await LayerReadSecurityResolver.FromServices(context.RequestServices)
                .ResolveResourceFilterAsync(target.UnmaskedResource, cancellationToken).ConfigureAwait(false)
            : null;
        return await lookup.FindAbsencesAsync(unmatched, resourceFilter, cancellationToken).ConfigureAwait(false) is { } absences
            ? (new AppendUpsertMatches(matches) { ExpectedAbsences = absences }, null)
            : (null, $"upsertMatchingField '{field.Name}' has a value that a feature outside this layer already uses. Send a different value.");
    }

    private sealed record AppendKeyLookup(IFeatureReader Reader, IFilterExpressionService Filters, MetadataV2Field Field)
    {
        internal const int BatchSize = 500;
        private static readonly SqlFragment EveryRow = new("1 = 1", []);

        internal required MetadataV2Object Resource { get; init; }

        internal required int StorageLayerId { get; init; }

        internal required VersionContext? VersionContext { get; init; }

        internal (FeatureQuery? Query, string? Error) QueryFor(string[] keys)
        {
            var literals = new List<FilterExpression>(keys.Length);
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

        [RequiresPublishedLayerScope]
        internal async Task<List<(string Key, Feature Row)>> ReadRowsAsync(FeatureQuery query, CancellationToken cancellationToken)
        {
            var rows = new List<(string Key, Feature Row)>();
            var offset = 0;
            QueryResult<Feature> page;
            do
            {
                page = await Reader.QueryAsync(StorageLayerId, offset == 0 ? query : query with { Offset = offset }, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var row in page.Items.IsDefault ? [] : page.Items)
                {
                    if (TryGetAppendAttribute(row.Attributes, Field.Name, out var raw) &&
                        NormalizeAppendMatchKey(raw, Field.Type) is { } key)
                    {
                        rows.Add((key, row));
                    }
                }

                offset += page.Items.IsDefault ? 0 : page.Items.Length;
            }
            while (page.HasMoreResults && !page.Items.IsDefaultOrEmpty);

            return rows;
        }

        // A published layer's filter decides which rows can be updated through it, but a key is unique across the
        // resource. The resource's own filter and row security still apply, so a row they hide is never disclosed.
        // Null when a row outside the layer already holds one of the keys.
        [RequiresPublishedLayerScope]
        internal async Task<ImmutableArray<ExpectedAbsence>?> FindAbsencesAsync(
            string[] unmatchedKeys, SqlFragment? resourceFilter, CancellationToken cancellationToken)
        {
            var absences = ImmutableArray.CreateBuilder<ExpectedAbsence>();
            foreach (var batch in unmatchedKeys.Chunk(BatchSize))
            {
                if (QueryFor(batch).Query is not { } query)
                {
                    continue;
                }

                var exposed = query with { EnforcedSqlFilter = resourceFilter ?? EveryRow };
                var stored = await ReadRowsAsync(exposed, cancellationToken).ConfigureAwait(false);
                if (stored.Exists(row => batch.Contains(row.Key)))
                {
                    return null;
                }

                absences.Add(new ExpectedAbsence(exposed) { RuledOutObjectIds = [.. stored.Select(static row => row.Row.Id)] });
            }

            return absences.ToImmutable();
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

    private static bool TryGetAppendAttribute<TAttributes>(
        TAttributes attributes,
        string fieldName,
        out object? value)
        where TAttributes : IReadOnlyDictionary<string, object?>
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

    private static bool IsExplicitAppendTrue(string text)
    {
        if (bool.TryParse(text, out var flag))
        {
            return flag;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) && numeric == 1;
    }
}
