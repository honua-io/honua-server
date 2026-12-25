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
        public required int[] PageIndexes { get; init; }
        public int Depth { get; init; }
    }

    // PageIndexes ascend: entry i is the position of the page entity under which entity i is nested.
    private readonly record struct ShapedParents
    {
        public required JsonObject[] Results { get; init; }
        public required long[] Ids { get; init; }
        public required string[] SelfLinks { get; init; }
        public required int[] PageIndexes { get; init; }

        public ShapedParents Kept(int pageEntities)
        {
            var count = PageIndexes.TakeWhile(index => index < pageEntities).Count();
            return count == Results.Length ? this : new()
            {
                Results = Results[..count],
                Ids = Ids[..count],
                SelfLinks = SelfLinks[..count],
                PageIndexes = PageIndexes[..count]
            };
        }
    }

    private readonly record struct ExpansionMembers(SensorThingsEntityPage[] Pages)
    {
        public List<JsonElement> Entities { get; } = [];
        public List<int> PageIndexes { get; } = [];
        public bool[] Cut { get; } = new bool[Pages.Length];
        public int[] Counts { get; } = new int[Pages.Length];
    }

    private readonly record struct ExpansionSlice
    {
        public required StaExpansion Expansion { get; init; }
        public required SensorThingsRelationship Relationship { get; init; }
        public required StaQueryPlan NestedPlan { get; init; }
        public required IReadOnlyDictionary<long, SensorThingsEntityPage> Pages { get; init; }
        public required int Capacity { get; init; }
        public required int EntitiesPerMember { get; init; }
    }

    private static async Task<JsonObject> ShapeEntityAsync(ShapingContext ctx, (string Set, JsonElement Entity, StaQueryPlan Plan) target)
        => (await ShapePageAsync(ctx, (target.Set, [target.Entity], target.Plan)).ConfigureAwait(false))[0];

    private static async Task<JsonObject[]> ShapePageAsync(ShapingContext ctx, (string Set, IReadOnlyList<JsonElement> Entities, StaQueryPlan Plan) page)
    {
        ctx.Budget.StartPage(page.Entities.Count, RequiredRelatedEntities(page.Plan));
        var shaped = await ShapeEntitiesAsync(ctx, new()
        {
            Set = page.Set,
            Entities = page.Entities,
            Plan = page.Plan,
            PageIndexes = [.. Enumerable.Range(0, page.Entities.Count)]
        }).ConfigureAwait(false);
        return shaped[..ctx.Budget.KeptPageEntities];
    }

    private static async Task<JsonObject[]> ShapeEntitiesAsync(ShapingContext ctx, ShapingBatch batch)
    {
        if (batch.Depth > StaQueryPlan.MaxExpansionDepth)
            throw new SensorThingsValidationException("$expand exceeds the maximum depth.");
        if (batch.Entities.Count == 0) return [];

        var parents = BuildBaseEntities(ctx.Http, batch);
        var relationships = SensorThingsRelationships.For(batch.Set);
        foreach (var expansion in batch.Plan.Expansions)
        {
            var kept = parents.Kept(ctx.Budget.KeptPageEntities);
            var slice = await FetchExpansionSliceAsync(ctx, (batch.Set, kept.Ids, expansion, relationships[expansion.Navigation])).ConfigureAwait(false);
            await AttachExpansionAsync(ctx, (kept, slice, batch.Depth)).ConfigureAwait(false);
        }

        ApplyProjection(parents.Results, batch.Plan);
        return parents.Results;
    }

    private static ShapedParents BuildBaseEntities(HttpContext http, ShapingBatch batch)
    {
        var (set, entities) = (batch.Set, batch.Entities);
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

        return new() { Results = results, Ids = ids, SelfLinks = selfLinks, PageIndexes = batch.PageIndexes };
    }

    private static async Task<ExpansionSlice> FetchExpansionSliceAsync(
        ShapingContext ctx,
        (string Set, long[] ParentIds, StaExpansion Expansion, SensorThingsRelationship Relationship) request)
    {
        var nestedPlan = NestedPlan(request.Expansion);
        var entitiesPerMember = 1 + RequiredRelatedEntities(nestedPlan);
        int? capacity = request.Relationship.Many ? ctx.Budget.CollectionCapacity(entitiesPerMember) : null;
        var fetchTop = !request.Relationship.Many ? 1 : (request.Expansion.Top == 0 ? 0 : request.Expansion.Top + 1);
        var effectiveFetchTop = fetchTop > 0 && capacity == 0 ? 1 : fetchTop;
        var skip = !request.Relationship.Many ? 0 : request.Expansion.Skip;
        var includeDerived = IncludeDerivedDatastreamIntervals(request.Relationship.Target, nestedPlan);
        var distinctIds = request.ParentIds.Distinct().ToArray();

        var pages = await FetchExpansionPagesAsync(ctx, request, (distinctIds, skip, effectiveFetchTop, includeDerived, capacity)).ConfigureAwait(false);
        return new()
        {
            Expansion = request.Expansion,
            Relationship = request.Relationship,
            NestedPlan = nestedPlan,
            Pages = pages,
            Capacity = capacity ?? 0,
            EntitiesPerMember = entitiesPerMember
        };
    }

    private static async Task<IReadOnlyDictionary<long, SensorThingsEntityPage>> FetchExpansionPagesAsync(
        ShapingContext ctx,
        (string Set, long[] ParentIds, StaExpansion Expansion, SensorThingsRelationship Relationship) request,
        (long[] DistinctIds, int Skip, int FetchTop, bool IncludeDerived, int? MaxTotalEntities) paging)
    {
        ctx.Budget.ChargeQuery();
        IReadOnlyDictionary<long, SensorThingsEntityPage> pages;
        if (paging.DistinctIds is [var parentId])
        {
            var single = await ctx.Store.QueryEntitiesAsync(
                request.Relationship.Target,
                new(request.Expansion.WhereSql, request.Expansion.WhereParameters, request.Expansion.OrderBySql, paging.Skip, paging.FetchTop,
                    request.Set, parentId, request.Expansion.Navigation, request.Expansion.Count, paging.IncludeDerived),
                ctx.Http.RequestAborted).ConfigureAwait(false);
            pages = new Dictionary<long, SensorThingsEntityPage>(1) { [parentId] = single };
        }
        else
        {
            pages = await ctx.Store.QueryExpandedEntitiesAsync(
                request.Relationship.Target, BuildExpandedQuery(request, paging), ctx.Http.RequestAborted).ConfigureAwait(false);
        }

        ctx.Budget.ChargeRows(pages.Values.Sum(static page => page.Entities.Count));
        return pages;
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
        var members = CollectExpansionMembers(ctx.Budget, step.Parents, step.Slice);
        var shapedMembers = await ShapeEntitiesAsync(ctx, new()
        {
            Set = step.Slice.Relationship.Target,
            Entities = members.Entities,
            Plan = step.Slice.NestedPlan,
            PageIndexes = [.. members.PageIndexes],
            Depth = step.Depth + 1
        }).ConfigureAwait(false);

        AssignExpansionMembers(step.Parents, step.Slice, (members, shapedMembers));
    }

    private static ExpansionMembers CollectExpansionMembers(ExpansionBudget budget, ShapedParents parents, ExpansionSlice slice)
    {
        var pages = parents.Ids.Select(id => slice.Pages.TryGetValue(id, out var found) ? found : new SensorThingsEntityPage([], 0) { IsRead = false }).ToArray();
        var wanted = pages.Select(page => Math.Min(page.Entities.Count, slice.Relationship.Many ? slice.Expansion.Top : 1)).ToArray();
        var allowance = slice.Relationship.Many ? AllotMembers(budget, (parents, slice), wanted) : wanted.Sum();
        var members = new ExpansionMembers(pages);
        for (var i = 0; i < parents.PageIndexes.Length && (!slice.Relationship.Many || parents.PageIndexes[i] < budget.KeptPageEntities); i++)
        {
            var take = Math.Min(wanted[i], allowance - members.Entities.Count);
            members.Cut[i] = take < wanted[i] || !pages[i].IsRead;
            members.Counts[i] = take;
            members.Entities.AddRange(pages[i].Entities.Take(take));
            members.PageIndexes.AddRange(Enumerable.Repeat(parents.PageIndexes[i], take));
        }

        return members;
    }

    private static int AllotMembers(ExpansionBudget budget, (ShapedParents Parents, ExpansionSlice Slice) expansion, int[] wanted)
    {
        var membersByPageEntity = new int[budget.KeptPageEntities];
        for (var i = 0; i < wanted.Length; i++) membersByPageEntity[expansion.Parents.PageIndexes[i]] += wanted[i];
        return budget.AllotMembers(membersByPageEntity, expansion.Slice.EntitiesPerMember, expansion.Slice.Capacity);
    }

    private static void AssignExpansionMembers(
        ShapedParents parents,
        ExpansionSlice slice,
        (ExpansionMembers Members, JsonObject[] Shaped) children)
    {
        var offset = 0;
        for (var i = 0; i < parents.Results.Length; i++)
        {
            var count = children.Members.Counts[i];
            var shaped = children.Shaped.AsSpan(offset, count);
            if (slice.Relationship.Many) AssignCollection(parents, slice, (i, children.Members, shaped.ToArray()));
            else parents.Results[i][slice.Expansion.Navigation] = count == 0 ? null : shaped[0];
            offset += count;
        }
    }

    private static void AssignCollection(
        ShapedParents parents,
        ExpansionSlice slice,
        (int Index, ExpansionMembers Members, JsonObject[] Shaped) collection)
    {
        var (parent, navigation) = (parents.Results[collection.Index], slice.Expansion.Navigation);
        var page = collection.Members.Pages[collection.Index];
        parent[navigation] = new JsonArray([.. collection.Shaped]);
        if (slice.Expansion.Count) parent[$"{navigation}@iot.count"] = page.Count;
        var nextSkip = (long)slice.Expansion.Skip + collection.Shaped.Length;
        var isPartial = collection.Members.Cut[collection.Index] || page.Entities.Count > collection.Shaped.Length;
        if (!isPartial || slice.Expansion.Top == 0 || nextSkip > int.MaxValue) return;

        var query = ExpansionQuery(slice.Expansion);
        query["$skip"] = nextSkip.ToString(CultureInfo.InvariantCulture);
        parent[$"{navigation}@iot.nextLink"] = QueryHelpers.AddQueryString($"{parents.SelfLinks[collection.Index]}/{navigation}", query);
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
