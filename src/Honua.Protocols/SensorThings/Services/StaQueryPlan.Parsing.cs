// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.SensorThings.Domain;

namespace Honua.Protocols.SensorThings.Services;

internal sealed record StaExpansion
{
    public required string Navigation { get; init; }
    public int Skip { get; init; }
    public int Top { get; init; }
    public string? WhereSql { get; init; }
    public required IReadOnlyList<object?> WhereParameters { get; init; }
    public required string OrderBySql { get; init; }
    public string? Select { get; init; }
    public string? Expand { get; init; }
    public bool Count { get; init; }
    public string? Filter { get; init; }
    public string? OrderBy { get; init; }
    public StaQueryPlan? NestedPlan { get; init; }
}

internal sealed partial class StaQueryPlan
{
    private static (List<StaProperty> Select, List<string> Navigations, StaQueryPlanResult? Failure) ParseSelectProperties(
        StaEntitySchema schema,
        string? rawSelect)
    {
        var select = new List<StaProperty>();
        var selectNavigations = new List<string>();
        if (rawSelect is null)
        {
            return (select, selectNavigations, null);
        }

        foreach (var name in rawSelect.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (name == "*")
            {
                select.AddRange(schema.Properties);
                selectNavigations.Add("@iot.selfLink");
                selectNavigations.AddRange(schema.NavigationProperties);
            }
            else if (string.Equals(name, "@iot.selfLink", StringComparison.OrdinalIgnoreCase))
                selectNavigations.Add("@iot.selfLink");
            else if (schema.TryGetProperty(name, out var property))
                select.Add(property);
            else if (schema.IsNavigationProperty(name))
                selectNavigations.Add(name);
            else
                return (select, selectNavigations, StaQueryPlanResult.BadRequest(
                    $"Property '{name}' cannot be selected on {schema.EntitySet}. Allowed: {schema.PropertyList}, {string.Join(", ", schema.NavigationProperties)}."));
        }

        return select.Count == 0 && selectNavigations.Count == 0
            ? (select, selectNavigations, StaQueryPlanResult.BadRequest("$select must name at least one property."))
            : (select, selectNavigations, null);
    }

    private static (List<StaExpansion> Expansions, StaQueryPlanResult? Failure) ParseAndMergeExpansions(
        StaEntitySchema schema,
        (string? RawExpand, int ExpansionDepth) input,
        StaFilterTranslator filterTranslator,
        ExpansionBudget expansionBudget)
    {
        var expansions = new List<StaExpansion>();
        if (input.RawExpand is null)
        {
            return (expansions, null);
        }

        foreach (var item in SplitTopLevel(input.RawExpand, ','))
        {
            var expansion = ParseExpansion(schema, item, filterTranslator, input.ExpansionDepth, expansionBudget, out var failure);
            if (expansion is null)
            {
                return (expansions, failure!.Value);
            }

            var duplicate = expansions.FindIndex(existing => existing.Navigation == expansion.Navigation);
            if (duplicate < 0)
            {
                expansions.Add(expansion);
                continue;
            }

            var (merged, mergeFailure) = MergeDuplicateExpansion(expansions[duplicate], expansion);
            if (mergeFailure is not null)
            {
                return (expansions, mergeFailure);
            }

            expansions[duplicate] = merged!;
        }

        return (expansions, null);
    }

    private static (StaExpansion? Merged, StaQueryPlanResult? Failure) MergeDuplicateExpansion(
        StaExpansion existing,
        StaExpansion incoming)
    {
        if (existing.Skip != incoming.Skip || existing.Top != incoming.Top || existing.Filter != incoming.Filter ||
            existing.OrderBy != incoming.OrderBy || existing.Select != incoming.Select || existing.Count != incoming.Count)
        {
            return (null, StaQueryPlanResult.BadRequest($"Conflicting options for expanded navigation '{incoming.Navigation}'."));
        }

        var existingChildren = existing.NestedPlan?.Expansions ?? [];
        var incomingChildren = incoming.NestedPlan?.Expansions ?? [];
        var (mergedChildren, childFailure) = MergeExpansionLists(existingChildren, incomingChildren);
        if (childFailure is not null)
        {
            return (null, childFailure);
        }

        var mergedExpand = string.Join(',', new[] { existing.Expand, incoming.Expand }.Where(static value => !string.IsNullOrWhiteSpace(value)));
        var mergedPlan = existing.NestedPlan?.WithExpansions(mergedChildren)
            ?? incoming.NestedPlan?.WithExpansions(mergedChildren);
        return (existing with { Expand = string.IsNullOrWhiteSpace(mergedExpand) ? null : mergedExpand, NestedPlan = mergedPlan }, null);
    }

    private static (List<StaExpansion> Merged, StaQueryPlanResult? Failure) MergeExpansionLists(
        IReadOnlyList<StaExpansion> existingList,
        IReadOnlyList<StaExpansion> incomingList)
    {
        var merged = new List<StaExpansion>(existingList);
        foreach (var incoming in incomingList)
        {
            var duplicate = merged.FindIndex(existing => existing.Navigation == incoming.Navigation);
            if (duplicate < 0)
            {
                merged.Add(incoming);
                continue;
            }

            var (combined, failure) = MergeDuplicateExpansion(merged[duplicate], incoming);
            if (failure is not null)
            {
                return (merged, failure);
            }

            merged[duplicate] = combined!;
        }

        return (merged, null);
    }
}
