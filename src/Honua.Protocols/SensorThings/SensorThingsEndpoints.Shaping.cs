// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Protocols.SensorThings.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Protocols.SensorThings;

internal static partial class SensorThingsEndpoints
{
    private readonly record struct ShapingContext(HttpContext Http, ISensorThingsEntityStore Store, ExpansionBudget Budget);

    private readonly record struct ShapingBatch
    {
        public required string Set { get; init; }
        public required IReadOnlyList<JsonElement> Entities { get; init; }
        public required StaQueryPlan Plan { get; init; }
        public int Depth { get; init; }
    }

    private readonly record struct ShapedParents(JsonObject[] Results, long[] Ids, string[] SelfLinks);

    private readonly record struct ExpansionSlice
    {
        public required StaExpansion Expansion { get; init; }
        public required SensorThingsRelationship Relationship { get; init; }
        public required StaQueryPlan NestedPlan { get; init; }
        public required IReadOnlyDictionary<long, SensorThingsEntityPage> Pages { get; init; }
    }

    private static async Task<JsonObject> ShapeEntityAsync(ShapingContext ctx, (string Set, JsonElement Entity, StaQueryPlan Plan) target)
    {
        var shaped = await ShapeEntitiesAsync(ctx, new() { Set = target.Set, Entities = [target.Entity], Plan = target.Plan, Depth = 0 }).ConfigureAwait(false);
        return shaped[0];
    }

    private static async Task<JsonObject[]> ShapeEntitiesAsync(ShapingContext ctx, ShapingBatch batch)
    {
        if (batch.Depth > StaQueryPlan.MaxExpansionDepth)
            throw new SensorThingsValidationException("$expand exceeds the maximum depth.");
        if (batch.Entities.Count == 0) return [];

        var parents = BuildBaseEntities(ctx.Http, batch.Set, batch.Entities);
        var relationships = SensorThingsRelationships.For(batch.Set);
        foreach (var expansion in batch.Plan.Expansions)
        {
            var slice = await FetchExpansionSliceAsync(ctx, (batch.Set, parents.Ids, expansion, relationships[expansion.Navigation])).ConfigureAwait(false);
            await AttachExpansionAsync(ctx, (parents, slice, batch.Depth)).ConfigureAwait(false);
        }

        ApplyProjection(parents.Results, batch.Plan);
        return parents.Results;
    }

    private static ShapedParents BuildBaseEntities(HttpContext http, string set, IReadOnlyList<JsonElement> entities)
    {
        var staBase = StaBase(http);
        var relationships = SensorThingsRelationships.For(set);
        var results = new JsonObject[entities.Count];
        var ids = new long[entities.Count];
        var selfLinks = new string[entities.Count];

        for (var i = 0; i < entities.Count; i++)
        {
            var result = JsonNode.Parse(entities[i].GetRawText())!.AsObject();
            var id = entities[i].GetProperty("@iot.id").GetInt64();
            var self = $"{staBase}/{set}({id.ToString(CultureInfo.InvariantCulture)})";
            result["@iot.selfLink"] = self;
            foreach (var relationship in relationships) result[$"{relationship.Key}@iot.navigationLink"] = $"{self}/{relationship.Key}";
            results[i] = result;
            ids[i] = id;
            selfLinks[i] = self;
        }

        return new(results, ids, selfLinks);
    }

    private static async Task<ExpansionSlice> FetchExpansionSliceAsync(
        ShapingContext ctx,
        (string Set, long[] ParentIds, StaExpansion Expansion, SensorThingsRelationship Relationship) request)
    {
        var nestedPlan = request.Expansion.NestedPlan
            ?? throw new SensorThingsValidationException("Invalid nested query.");
        var fetchTop = !request.Relationship.Many ? 1 : (request.Expansion.Top == 0 ? 0 : request.Expansion.Top + 1);
        var effectiveFetchTop = fetchTop > 0 && ctx.Budget.EntitiesRemaining <= 0 ? 1 : fetchTop;
        var skip = !request.Relationship.Many ? 0 : request.Expansion.Skip;
        var includeDerived = IncludeDerivedDatastreamIntervals(request.Relationship.Target, nestedPlan);
        var distinctIds = request.ParentIds.Distinct().ToArray();

        ctx.Budget.ChargeQuery();
        IReadOnlyDictionary<long, SensorThingsEntityPage> pages;
        if (distinctIds.Length == 1)
        {
            var single = await ctx.Store.QueryEntitiesAsync(
                request.Relationship.Target,
                new(request.Expansion.WhereSql, request.Expansion.WhereParameters, request.Expansion.OrderBySql, skip, effectiveFetchTop,
                    request.Set, distinctIds[0], request.Expansion.Navigation, request.Expansion.Count, includeDerived),
                ctx.Http.RequestAborted).ConfigureAwait(false);
            pages = new Dictionary<long, SensorThingsEntityPage>(1) { [distinctIds[0]] = single };
        }
        else
        {
            var expandedQuery = BuildExpandedQuery(request, (distinctIds, skip, effectiveFetchTop, includeDerived, ctx.Budget.EntitiesRemaining));
            pages = await ctx.Store.QueryExpandedEntitiesAsync(
                request.Relationship.Target, expandedQuery, ctx.Http.RequestAborted).ConfigureAwait(false);
        }

        return new() { Expansion = request.Expansion, Relationship = request.Relationship, NestedPlan = nestedPlan, Pages = pages };
    }

    private static SensorThingsExpandedEntityQuery BuildExpandedQuery(
        (string Set, long[] ParentIds, StaExpansion Expansion, SensorThingsRelationship Relationship) request,
        (long[] DistinctIds, int Skip, int FetchTop, bool IncludeDerived, int? MaxTotalEntities) paging) => new()
        {
            WhereSql = request.Expansion.WhereSql,
            Parameters = request.Expansion.WhereParameters,
            OrderBySql = request.Expansion.OrderBySql,
            Skip = paging.Skip,
            Top = paging.FetchTop,
            ParentSet = request.Set,
            ParentIds = paging.DistinctIds,
            Navigation = request.Expansion.Navigation,
            Count = request.Expansion.Count,
            IncludeDerivedDatastreamIntervals = paging.IncludeDerived,
            MaxTotalEntities = paging.MaxTotalEntities
        };

    private static async Task AttachExpansionAsync(
        ShapingContext ctx,
        (ShapedParents Parents, ExpansionSlice Slice, int Depth) step)
    {
        var (allChildren, sliceCounts, parentPages) = CollectExpansionChildren(ctx.Budget, step.Parents.Ids, step.Slice);
        var shapedChildren = allChildren.Count > 0
            ? await ShapeEntitiesAsync(ctx, new() { Set = step.Slice.Relationship.Target, Entities = allChildren, Plan = step.Slice.NestedPlan, Depth = step.Depth + 1 }).ConfigureAwait(false)
            : [];

        AssignExpansionChildren(step.Parents, step.Slice, (shapedChildren, sliceCounts, parentPages));
    }

    private static (List<JsonElement> AllChildren, int[] SliceCounts, SensorThingsEntityPage[] ParentPages) CollectExpansionChildren(
        ExpansionBudget budget,
        long[] parentIds,
        ExpansionSlice slice)
    {
        var allChildren = new List<JsonElement>();
        var sliceCounts = new int[parentIds.Length];
        var parentPages = new SensorThingsEntityPage[parentIds.Length];
        for (var i = 0; i < parentIds.Length; i++)
        {
            var relatedPage = slice.Pages.TryGetValue(parentIds[i], out var found) ? found : new SensorThingsEntityPage([], 0);
            parentPages[i] = relatedPage;
            if (!slice.Relationship.Many)
            {
                if (relatedPage.Entities.Count > 0)
                {
                    budget.ChargeEntities(1);
                    allChildren.Add(relatedPage.Entities[0]);
                    sliceCounts[i] = 1;
                }
            }
            else
            {
                var take = Math.Min(relatedPage.Entities.Count, slice.Expansion.Top);
                budget.ChargeEntities(take);
                for (var j = 0; j < take; j++) allChildren.Add(relatedPage.Entities[j]);
                sliceCounts[i] = take;
            }
        }

        return (allChildren, sliceCounts, parentPages);
    }

    private static void AssignExpansionChildren(
        ShapedParents parents,
        ExpansionSlice slice,
        (JsonObject[] ShapedChildren, int[] SliceCounts, SensorThingsEntityPage[] ParentPages) children)
    {
        var offset = 0;
        for (var i = 0; i < parents.Results.Length; i++)
        {
            var count = children.SliceCounts[i];
            if (!slice.Relationship.Many)
            {
                parents.Results[i][slice.Expansion.Navigation] = count == 0 ? null : children.ShapedChildren[offset];
            }
            else
            {
                var nested = new JsonArray();
                for (var j = 0; j < count; j++) nested.Add((JsonNode)children.ShapedChildren[offset + j]);
                parents.Results[i][slice.Expansion.Navigation] = nested;
                var relatedPage = children.ParentPages[i];
                if (slice.Expansion.Count) parents.Results[i][$"{slice.Expansion.Navigation}@iot.count"] = relatedPage.Count;
                var nextSkip = (long)slice.Expansion.Skip + slice.Expansion.Top;
                if (relatedPage.Entities.Count > slice.Expansion.Top && slice.Expansion.Top > 0 && nextSkip <= int.MaxValue)
                {
                    var query = ExpansionQuery(slice.Expansion);
                    query["$skip"] = nextSkip.ToString(CultureInfo.InvariantCulture);
                    parents.Results[i][$"{slice.Expansion.Navigation}@iot.nextLink"] = QueryHelpers.AddQueryString($"{parents.SelfLinks[i]}/{slice.Expansion.Navigation}", query);
                }
            }

            offset += count;
        }
    }

    private static void ApplyProjection(JsonObject[] results, StaQueryPlan plan)
    {
        if (!plan.HasProjection) return;
        var members = plan.ProjectedMembers
            .Concat(plan.Expansions.SelectMany(e => new[] { $"{e.Navigation}@iot.nextLink", $"{e.Navigation}@iot.count" }))
            .ToArray();
        for (var i = 0; i < results.Length; i++)
        {
            results[i] = StaProjection.ProjectEntity(results[i], members);
        }
    }

    private static bool IncludeDerivedDatastreamIntervals(string set, StaQueryPlan plan)
    {
        if (!string.Equals(set, "Datastreams", StringComparison.Ordinal) || !plan.HasProjection)
        {
            return true;
        }

        foreach (var member in plan.ProjectedMembers)
        {
            if (member is "phenomenonTime" or "resultTime" or "observedArea")
            {
                return true;
            }
        }

        return false;
    }
}
