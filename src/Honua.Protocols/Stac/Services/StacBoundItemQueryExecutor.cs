// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Federation.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.Stac.Services;

internal static class StacBoundItemQueryExecutor
{
    [RequiresPublishedLayerScope]
    public static async Task<ImmutableArray<Feature>> QueryAsync(
        IFeatureReader reader,
        int layerId,
        MetadataV2Object resource,
        FeatureQuery baseQuery,
        ImmutableArray<string> itemIds,
        FilterExpression? candidateFilter,
        CancellationToken cancellationToken)
    {
        if (baseQuery.SqlFilter is not null)
        {
            throw new NotSupportedException(
                "Combining STAC ids with a provider-specific SQL filter is not supported for storage-bound layers.");
        }

        var requestedOrder = itemIds
            .Select((itemId, index) => (itemId, index))
            .GroupBy(static pair => pair.itemId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().index, StringComparer.Ordinal);
        var candidates = new Dictionary<long, Feature>();
        var candidateLimit = checked(itemIds.Length + 1);

        foreach (var field in StacItemIdWhereBuilder.GetCandidateFields(resource))
        {
            if (!StacItemIdWhereBuilder.TryBuildFieldMatch(field, itemIds, out var where))
            {
                continue;
            }

            var query = baseQuery with
            {
                Where = StacItemIdWhereBuilder.Combine(baseQuery.Where, where),
                Offset = null,
                Limit = candidateLimit,
                OrderBy = null,
                OutFields = null
            };
            var result = await StacPageReader.ReadAsync(reader, layerId, query, true, cancellationToken).ConfigureAwait(false);
            if (result.TotalCount > itemIds.Length || result.Items.Length > itemIds.Length || result.HasMoreResults)
            {
                throw new StacItemIdConflictException(
                    $"STAC item id candidate query exceeded the {itemIds.Length}-feature safety limit.");
            }

            foreach (var feature in result.Items)
            {
                candidates.TryAdd(feature.Id, feature);
            }
        }

        var matched = candidates.Values
            .Select(feature => (Feature: feature, ItemId: StacMappingService.ResolveItemId(feature, resource)))
            .Where(candidate => requestedOrder.ContainsKey(candidate.ItemId))
            .ToImmutableArray();

        if (candidateFilter is not null)
        {
            matched = matched
                .Where(candidate => InMemoryFilterEvaluator.Evaluate(
                    candidateFilter,
                    BuildPropertyBag(candidate.Feature, resource)))
                .ToImmutableArray();
        }

        var duplicateItemId = matched
            .GroupBy(static candidate => candidate.ItemId, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Skip(1).Any());
        if (duplicateItemId is not null)
        {
            throw new StacItemIdConflictException(
                $"STAC item id '{duplicateItemId.Key}' resolves to multiple provider features.");
        }

        var features = matched.Select(static candidate => candidate.Feature).ToImmutableArray();
        if (baseQuery.OrderBy is { IsDefaultOrEmpty: false } orderBy)
        {
            return FeatureOrdering.Apply(features, new FeatureSort(orderBy, resource), cancellationToken);
        }

        return matched
            .OrderBy(candidate => requestedOrder[candidate.ItemId])
            .ThenBy(static candidate => candidate.Feature.Id)
            .Select(static candidate => candidate.Feature)
            .ToImmutableArray();
    }

    internal static Dictionary<string, JsonElement> BuildPropertyBag(
        Feature feature,
        MetadataV2Object resource)
    {
        var properties = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in feature.Attributes)
        {
            if (resource.IsHiddenSchemaField(attribute.Key))
            {
                continue;
            }

            properties[attribute.Key] = SerializePropertyValue(attribute.Value);
        }

        var primaryIdField = resource.FindPrimaryIdField();
        if (primaryIdField is not null && !primaryIdField.Hidden && !properties.ContainsKey(primaryIdField.Name))
        {
            properties[primaryIdField.Name] = SerializePropertyValue(feature.Id);
        }

        return properties;
    }

    private const int MaxCollectionDepth = 32;

    private static JsonElement SerializePropertyValue(object? value, int depth = 0)
    {
        if (value is null or DBNull)
        {
            return JsonSerializer.SerializeToElement((string?)null, StacJsonContext.Default.String);
        }

        if (value is JsonElement { ValueKind: JsonValueKind.Undefined })
        {
            return JsonSerializer.SerializeToElement((string?)null, StacJsonContext.Default.String);
        }

        var typeInfo = StacJsonContext.Default.GetTypeInfo(value.GetType());
        if (typeInfo is not null)
        {
            return JsonSerializer.SerializeToElement(value, typeInfo);
        }

        if (value is Array or (IEnumerable and not string and not byte[] and not IDictionary))
        {
            return SerializeEnumerable((IEnumerable)value, depth);
        }

        return JsonSerializer.SerializeToElement(
            Convert.ToString(value, CultureInfo.InvariantCulture),
            StacJsonContext.Default.String);
    }

    private static JsonElement SerializeEnumerable(IEnumerable enumerable, int depth)
    {
        if (depth >= MaxCollectionDepth)
        {
            throw new NotSupportedException(
                $"STAC property collection nesting exceeded depth limit of {MaxCollectionDepth}.");
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in enumerable)
            {
                SerializePropertyValue(item, depth + 1).WriteTo(writer);
            }

            writer.WriteEndArray();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
