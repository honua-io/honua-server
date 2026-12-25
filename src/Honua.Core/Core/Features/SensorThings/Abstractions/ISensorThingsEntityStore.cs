// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.SensorThings.Abstractions;

// Intentional divergence from IFeatureQueryService / IFeatureEditPipeline:
// OGC SensorThings API v1.0/v1.1 models an eight-entity relational sensing graph backed by
// dedicated sta_* tables and partitioned observation storage (supporting deep inserts,
// HistoricalLocation side effects, Table 23 cascade deletes, and navigation-path OData
// filters) rather than generic feature layers. Shared OData filter parsing and SQL
// translation primitives (IFilterExpressionService / PostgresSqlFilterTranslator) are reused
// directly without duplicating filter semantics.
public interface ISensorThingsEntityStore
{
    Honua.Core.Queries.Filters.SqlFragment TranslateFilter(string entitySet, Honua.Core.Queries.Filters.FilterExpression expression);
    Honua.Core.Queries.Filters.SqlFragment TranslateOrderExpression(string entitySet, Honua.Core.Queries.Filters.FilterExpression expression);
    Task<JsonElement?> GetEntityAsync(string entitySet, long id, CancellationToken cancellationToken);

    Task<SensorThingsEntityPage> QueryEntitiesAsync(string entitySet, SensorThingsEntityQuery query, CancellationToken cancellationToken);

    async Task<IReadOnlyDictionary<long, SensorThingsEntityPage>> QueryExpandedEntitiesAsync(
        string entitySet,
        SensorThingsExpandedEntityQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var pages = new Dictionary<long, SensorThingsEntityPage>(query.ParentIds.Count);
        long retained = 0;
        var rowLimit = query.MaxTotalEntities.HasValue
            ? query.MaxTotalEntities.Value <= 0
                ? 0L
                : (long)query.MaxTotalEntities.Value + query.ParentIds.Count
            : long.MaxValue;
        var effectiveTop = query.MaxTotalEntities is <= 0 && query.Top > 0 ? 1 : query.Top;
        foreach (var parentId in query.ParentIds)
        {
            var page = await QueryEntitiesAsync(
                entitySet,
                new SensorThingsEntityQuery(
                    query.WhereSql,
                    query.Parameters,
                    query.OrderBySql,
                    query.Skip,
                    effectiveTop,
                    query.ParentSet,
                    parentId,
                    query.Navigation,
                    query.Count,
                    query.IncludeDerivedDatastreamIntervals),
                cancellationToken).ConfigureAwait(false);
            pages[parentId] = page;
            retained += Math.Min(page.Entities.Count, Math.Max(1, effectiveTop));
            if (retained > rowLimit)
            {
                break;
            }
        }

        return pages;
    }

    Task<long> CreateEntityAsync(string entitySet, JsonElement body, CancellationToken cancellationToken);

    Task<IReadOnlyList<long>> CreateEntityBatchAsync(string entitySet, IReadOnlyList<JsonElement> bodies, CancellationToken cancellationToken);

    Task<bool> PatchEntityAsync(string entitySet, long id, JsonElement body, CancellationToken cancellationToken);

    Task<bool> DeleteEntityAsync(string entitySet, long id, CancellationToken cancellationToken);

    Task<long> CountUnresolvedFeaturesAsync(CancellationToken cancellationToken);
}

public sealed record SensorThingsEntityQuery(string? WhereSql, IReadOnlyList<object?> Parameters,
    string OrderBySql, int Skip, int Top, string? ParentSet = null, long? ParentId = null, string? Navigation = null, bool Count = false,
    bool IncludeDerivedDatastreamIntervals = true);

public sealed record SensorThingsExpandedEntityQuery
{
    public string? WhereSql { get; init; }
    public required IReadOnlyList<object?> Parameters { get; init; }
    public required string OrderBySql { get; init; }
    public int Skip { get; init; }
    public int Top { get; init; }
    public required string ParentSet { get; init; }
    public required IReadOnlyList<long> ParentIds { get; init; }
    public required string Navigation { get; init; }
    public bool Count { get; init; }
    public bool IncludeDerivedDatastreamIntervals { get; init; } = true;
    public int? MaxTotalEntities { get; init; }
}

public sealed record SensorThingsEntityPage(IReadOnlyList<JsonElement> Entities, long Count)
{
    // False when the store stopped at the row limit before it came to this parent.
    public bool IsRead { get; init; } = true;
}

public sealed class SensorThingsValidationException : Exception
{
    public SensorThingsValidationException(string message) : base(message) { }
}

public sealed class SensorThingsConflictException : Exception
{
    public SensorThingsConflictException(string message) : base(message) { }
}
