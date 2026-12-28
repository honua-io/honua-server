// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Features.FeatureStore;

internal sealed partial class PostgresFeatureStoreRefactored
{
    private sealed class OptimizedQueryContext<T>
    {
        public required int LayerId { get; init; }
        public required FeatureQuery Query { get; init; }
        public required CoreGeometryStorageType GeometryStorageType { get; init; }
        public required Func<FeatureDataAccess, Task<(ImmutableArray<T> Items, long? TotalCount)>> ExecuteAsync { get; init; }
    }

    private sealed class StreamOptimizedFallbackContext<T>
    {
        public required int LayerId { get; init; }
        public required FeatureQuery Query { get; init; }
        public required CoreGeometryStorageType GeometryStorageType { get; init; }
        public required IAsyncEnumerable<T> Stream { get; init; }
        public required Func<T, ImmutableDictionary<string, object?>> GetAttributes { get; init; }
        public required Func<T, T> RemoveInternal { get; init; }
    }

    internal static FeatureEditBatch ApplyMaskedFieldsToEditBatch(
        FeatureEditBatch editBatch,
        ImmutableArray<string> maskedFields)
    {
        if (maskedFields.IsDefaultOrEmpty)
        {
            return editBatch;
        }

        if (!editBatch.Preconditions.IsDefaultOrEmpty)
        {
            editBatch = editBatch with
            {
                Preconditions = editBatch.Preconditions
                    .Select(precondition => precondition with
                    {
                        MaskedFields = MergeUniqueNames(precondition.MaskedFields, maskedFields)
                    })
                    .ToImmutableArray()
            };
        }

        if (!editBatch.Updates.IsDefaultOrEmpty)
        {
            editBatch = editBatch with
            {
                Updates = editBatch.Updates
                    .Select(feature => MergePreservedAttributeNames(feature, maskedFields))
                    .ToImmutableArray()
            };
        }

        if (!editBatch.Operations.IsDefaultOrEmpty)
        {
            editBatch = ApplyMaskedFieldsToOperations(editBatch, maskedFields);
        }

        return editBatch;
    }

    private static FeatureEditBatch ApplyMaskedFieldsToOperations(
        FeatureEditBatch editBatch,
        ImmutableArray<string> maskedFields)
    {
        var updatedOperations = ImmutableArray.CreateBuilder<FeatureEditOperation>(editBatch.Operations.Length);
        var changed = false;
        foreach (var operation in editBatch.Operations)
        {
            if (operation.Kind == FeatureEditOperationKind.Update && operation.Feature.HasValue)
            {
                updatedOperations.Add(operation with
                {
                    Feature = MergePreservedAttributeNames(operation.Feature.Value, maskedFields)
                });
                changed = true;
            }
            else
            {
                updatedOperations.Add(operation);
            }
        }

        return changed
            ? editBatch with { Operations = updatedOperations.MoveToImmutable() }
            : editBatch;
    }

    private static Feature MergePreservedAttributeNames(Feature feature, ImmutableArray<string> maskedFields)
    {
        var maskedSet = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var attributes = feature.Attributes.IsEmpty
            ? feature.Attributes
            : feature.Attributes.RemoveRange(feature.Attributes.Keys.Where(maskedSet.Contains));
        var removals = feature.ExplicitAttributeRemovals.IsDefaultOrEmpty
            ? feature.ExplicitAttributeRemovals
            : [.. feature.ExplicitAttributeRemovals.Where(name => !maskedSet.Contains(name))];
        return feature with
        {
            Attributes = attributes,
            ExplicitAttributeRemovals = removals,
            PreservedAttributeNames = MergeUniqueNames(feature.PreservedAttributeNames, maskedFields)
        };
    }

    private static ImmutableArray<string> MergeUniqueNames(
        ImmutableArray<string> existing,
        ImmutableArray<string> additions)
    {
        if (existing.IsDefaultOrEmpty)
        {
            return additions;
        }

        var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableArray.CreateBuilder<string>(existing.Length + additions.Length);
        builder.AddRange(existing);
        foreach (var name in additions)
        {
            if (seen.Add(name))
            {
                builder.Add(name);
            }
        }

        return builder.ToImmutable();
    }

    private async Task<QueryResult<Feature>> QueryWithReadStateTokensAsync(
        int layerId,
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var secured = await ApplyPermanentFilterAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        var maskedFields = secured.EnforcedMaskedFields ?? ImmutableArray<string>.Empty;
        if (maskedFields.IsDefaultOrEmpty || secured.ExcludeAttributes)
        {
            return await ExecuteSecuredFormatQueryAsync(
                layerId, secured,
                _queryBuilder.BuildSelectQuery,
                _dataAccess.ExecuteSelectQueryAsync,
                QueryOptimizedAsync,
                cancellationToken).ConfigureAwait(false);
        }

        var unmaskedQuery = secured with { EnforcedMaskedFields = ImmutableArray<string>.Empty };
        var result = await ExecuteSecuredFormatQueryAsync(
            layerId, unmaskedQuery,
            _queryBuilder.BuildSelectQuery,
            _dataAccess.ExecuteSelectQueryAsync,
            QueryOptimizedAsync,
            cancellationToken).ConfigureAwait(false);
        return MaskQueryResultWithStateTokens(result, maskedFields);
    }

    internal static QueryResult<Feature> MaskQueryResultWithStateTokens(
        QueryResult<Feature> result,
        ImmutableArray<string> maskedFields)
    {
        if (result.Items.IsDefaultOrEmpty)
        {
            return result;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableArray.CreateBuilder<Feature>(result.Items.Length);
        foreach (var feature in result.Items)
        {
            builder.Add(MaskFeatureWithStateToken(feature, masked));
        }

        return result with { Items = builder.MoveToImmutable() };
    }

    internal static Feature MaskFeatureWithStateToken(Feature feature, HashSet<string> masked)
        => feature with
        {
            ReadStateToken = FeatureStateToken.Compute(feature),
            EditValidationAttributes = feature.Attributes,
            Attributes = feature.Attributes.RemoveRange(feature.Attributes.Keys.Where(masked.Contains))
        };

    private async Task<QueryResult<T>> ExecutePostgresOptimizedQueryAsync<T>(
        FeatureDataAccess postgresDataAccess,
        OptimizedQueryContext<T> context,
        CancellationToken cancellationToken)
    {
        var (items, windowTotal) = await context.ExecuteAsync(postgresDataAccess).ConfigureAwait(false);
        if (items.Length == 0)
        {
            return await CountEmptyPageAsync<T>(
                context.LayerId, context.Query, context.GeometryStorageType, cancellationToken).ConfigureAwait(false);
        }

        var total = windowTotal ?? items.Length;
        var pageOffset = context.Query.Offset ?? 0;
        return QueryResult<T>.Create(total, items, total > pageOffset + items.Length);
    }

    private async Task<QueryResult<T>> ExecuteStreamOptimizedFallbackAsync<T>(
        StreamOptimizedFallbackContext<T> context,
        CancellationToken cancellationToken)
    {
        var capacity = context.Query.Limit is > 0 and < int.MaxValue ? Math.Min(context.Query.Limit.Value, 1024) : 256;
        var features = ImmutableArray.CreateBuilder<T>(capacity);
        long totalCount = 0;
        var hasCountColumn = false;

        await foreach (var feature in context.Stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!hasCountColumn &&
                context.GetAttributes(feature).TryGetValue(FeatureQueryEncoding.InternalTotalCountColumn, out var totalCountValue) &&
                totalCountValue is not null)
            {
                totalCount = Convert.ToInt64(totalCountValue, CultureInfo.InvariantCulture);
                hasCountColumn = true;
            }

            features.Add(context.RemoveInternal(feature));
        }

        if (!hasCountColumn)
        {
            totalCount = features.Count;
        }

        if (features.Count == 0)
        {
            return await CountEmptyPageAsync<T>(
                context.LayerId, context.Query, context.GeometryStorageType, cancellationToken).ConfigureAwait(false);
        }

        var offset = context.Query.Offset ?? 0;
        var hasMoreResults = totalCount > offset + features.Count;
        return QueryResult<T>.Create(totalCount, features.DrainToImmutable(), hasMoreResults);
    }
}
