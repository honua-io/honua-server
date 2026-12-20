// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.SensorThings.Services;

internal sealed partial class StaQueryPlan
{
    internal const int MaxExpansionDepth = 4;
    internal const int MaxExpansionNodes = 64;

    private sealed class ExpansionBudget
    {
        public int Remaining { get; set; } = MaxExpansionNodes;

        public bool TryConsume()
        {
            if (Remaining <= 0)
            {
                return false;
            }

            Remaining--;
            return true;
        }
    }
    private StaQueryPlan(
        StaEntitySchema schema,
        StaQueryOptions options,
        string? whereSql,
        IReadOnlyList<object?> whereParameters,
        string orderBySql,
        IReadOnlyList<StaProperty> select,
        IReadOnlyList<string> selectNavigations,
        IReadOnlyList<StaExpansion> expansions)
    {
        Schema = schema;
        Options = options;
        WhereSql = whereSql;
        WhereParameters = whereParameters;
        OrderBySql = orderBySql;
        Select = select;
        SelectNavigations = selectNavigations;
        Expansions = expansions;
    }

    public StaEntitySchema Schema { get; }

    public StaQueryOptions Options { get; }

    public string? WhereSql { get; }

    public IReadOnlyList<object?> WhereParameters { get; }

    public string OrderBySql { get; }

    public IReadOnlyList<StaProperty> Select { get; }

    public IReadOnlyList<string> SelectNavigations { get; }

    public IReadOnlyList<StaExpansion> Expansions { get; }

    public bool HasProjection => Options.Select is not null;

    public IReadOnlyList<string> ProjectedMembers =>
    [
        .. Select.Select(property => property.EmittedMember),
        .. SelectNavigations,
        .. Expansions.Select(expansion => expansion.Navigation),
    ];

    public StaExpansion? Expansion(string navigation) =>
        Expansions.FirstOrDefault(item =>
            string.Equals(item.Navigation, navigation, StringComparison.OrdinalIgnoreCase));

    public static StaQueryPlanResult Create(
        HttpRequest request,
        StaEntitySchema schema,
        StaFilterTranslator filterTranslator)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CreateFromOptions(StaQueryOptions.FromRequest(request), schema, filterTranslator);
    }

    internal static StaQueryPlanResult CreateFromOptions(
        StaQueryOptions options,
        StaEntitySchema schema,
        StaFilterTranslator filterTranslator)
        => CreateFromOptionsAtDepth(options, (schema, 0), filterTranslator, new ExpansionBudget());

    private StaQueryPlan WithExpansions(IReadOnlyList<StaExpansion> expansions)
        => new(Schema, Options, WhereSql, WhereParameters, OrderBySql, Select, SelectNavigations, expansions);

    private static StaQueryPlanResult CreateFromOptionsAtDepth(
        StaQueryOptions options,
        (StaEntitySchema Schema, int ExpansionDepth) target,
        StaFilterTranslator filterTranslator,
        ExpansionBudget expansionBudget)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target.Schema);
        ArgumentNullException.ThrowIfNull(filterTranslator);
        if (target.ExpansionDepth > MaxExpansionDepth)
            return StaQueryPlanResult.BadRequest("$expand exceeds the maximum depth.");

        var filter = filterTranslator.Translate(target.Schema, options.Filter);
        if (!filter.IsSuccess)
            return StaQueryPlanResult.BadRequest(filter.Error ?? "Invalid $filter.");

        var order = filterTranslator.TranslateOrderExpressions(target.Schema, options.OrderBy);
        if (!order.IsSuccess)
            return StaQueryPlanResult.BadRequest(order.Error ?? "Invalid $orderby.");

        var (select, selectNavigations, selectFailure) = ParseSelectProperties(target.Schema, options.Select);
        if (selectFailure is { } failedSelect)
            return failedSelect;

        var (expansions, expandFailure) = ParseAndMergeExpansions(target.Schema, (options.Expand, target.ExpansionDepth), filterTranslator, expansionBudget);
        if (expandFailure is { } failedExpand)
            return failedExpand;

        return StaQueryPlanResult.Success(new StaQueryPlan(
            target.Schema, options, filter.Sql,
            filter.Parameters.Concat(order.Parameters).ToArray(),
            SqlFragmentHelpers.RenumberSqlFragmentParameters(order.Sql ?? target.Schema.DefaultOrderBySql, filter.Parameters.Count),
            select, selectNavigations, expansions));
    }

    // Recognise this STA relationship so explicit requests receive 501, while never
    // projecting an empty selection or directing clients to a link we do not expose.
    private static bool IsUnavailableNavigation(StaEntitySchema schema, string name) => false;

    private static StaExpansion? ParseExpansion(
        StaEntitySchema schema,
        string item,
        StaFilterTranslator filterTranslator,
        int expansionDepth,
        ExpansionBudget expansionBudget,
        out StaQueryPlanResult? failure)
    {
        failure = null;
        if (!expansionBudget.TryConsume())
        {
            failure = StaQueryPlanResult.BadRequest($"$expand exceeds the maximum of {MaxExpansionNodes} expansions.");
            return null;
        }
        var name = item;
        string? nested = null;

        var open = item.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            if (!item.EndsWith(')'))
            {
                failure = StaQueryPlanResult.BadRequest($"'{item}' is not a valid $expand item: unbalanced parentheses.");
                return null;
            }

            name = item[..open];
            nested = item[(open + 1)..^1];
        }

        name = name.Trim();
        var slash = name.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            var tail = name[(slash + 1)..];
            if (name.Split('/').Length > MaxExpansionDepth || tail.Length == 0)
            {
                failure = StaQueryPlanResult.BadRequest("$expand exceeds the maximum depth.");
                return null;
            }
            nested = "$expand=" + tail + (nested is null ? string.Empty : "(" + nested + ")");
            name = name[..slash];
        }
        if (!schema.IsNavigationProperty(name))
        {
            failure = StaQueryPlanResult.BadRequest(
                $"'{name}' is not a navigation property of {schema.EntitySet}. Allowed: {string.Join(", ", schema.NavigationProperties)}.");
            return null;
        }

        // Validate each path level against the target entity's canonical schema.
        var relationship = SensorThingsRelationships.For(schema.EntitySet).FirstOrDefault(r => r.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
        var expandedSchema = relationship.Value is null ? null : StaEntitySchema.For(relationship.Value.Target);
        name = relationship.Key ?? name;

        if (IsUnavailableNavigation(schema, name))
        {
            failure = StaQueryPlanResult.NotImplemented("FeaturesOfInterest are not exposed by this server.");
            return null;
        }

        if (expandedSchema is null)
        {
            failure = StaQueryPlanResult.NotImplemented(
                $"$expand={name} is not supported on {schema.EntitySet}. This server expands Thing, Sensor, ObservedProperty and Observations on Datastreams; follow the entity's @iot.navigationLink otherwise.");
            return null;
        }

        var skip = 0;
        var top = StaQueryOptions.DefaultTop;
        string? nestedFilter = null;
        string? nestedOrderBy = null;
        string? nestedSelect = null;
        string? nestedExpand = null;
        var nestedCount = false;

        var seenOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var option in SplitTopLevel(nested ?? string.Empty, ';'))
        {
            var separator = option.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                failure = StaQueryPlanResult.BadRequest($"'{option}' is not a valid nested $expand option.");
                return null;
            }

            var key = option[..separator].Trim();
            var value = option[(separator + 1)..].Trim();
            if (!seenOptions.Add(key))
            {
                failure = StaQueryPlanResult.BadRequest($"Duplicate nested option '{key}' inside $expand.");
                return null;
            }

            switch (key.ToLowerInvariant())
            {
                case "$top":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out top) || top < 0)
                    {
                        failure = StaQueryPlanResult.BadRequest($"Nested $top '{value}' must be a non-negative integer.");
                        return null;
                    }

                    top = Math.Min(top, StaQueryOptions.NestedMaxTop);
                    break;
                case "$skip":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out skip) || skip < 0)
                    {
                        failure = StaQueryPlanResult.BadRequest($"Nested $skip '{value}' must be a non-negative integer.");
                        return null;
                    }

                    break;
                case "$filter":
                    nestedFilter = value;
                    break;
                case "$orderby":
                    nestedOrderBy = value;
                    break;
                case "$select":
                    nestedSelect = value;
                    break;
                case "$expand":
                    nestedExpand = value;
                    break;
                case "$count":
                    if (!bool.TryParse(value, out nestedCount))
                    {
                        failure = StaQueryPlanResult.BadRequest("Nested $count must be true or false.");
                        return null;
                    }
                    break;
                default:
                    failure = StaQueryPlanResult.NotImplemented(
                        $"Nested option '{key}' is not supported inside $expand. Supported: $top, $skip, $filter, $orderby, $select, $expand, $count.");
                    return null;
            }
        }

        var nestedOptions = new StaQueryOptions
        {
            Top = top,
            Skip = skip,
            Filter = nestedFilter,
            OrderBy = nestedOrderBy,
            Select = nestedSelect,
            Expand = nestedExpand,
            Count = nestedCount
        };
        var nestedPlanResult = CreateFromOptionsAtDepth(nestedOptions, (expandedSchema, expansionDepth + 1), filterTranslator, expansionBudget);
        if (!nestedPlanResult.IsSuccess)
        {
            failure = nestedPlanResult;
            return null;
        }

        var nestedPlan = nestedPlanResult.Plan!;
        return new StaExpansion
        {
            Navigation = name,
            Skip = skip,
            Top = top,
            WhereSql = nestedPlan.WhereSql,
            WhereParameters = nestedPlan.WhereParameters,
            OrderBySql = nestedPlan.OrderBySql,
            Select = nestedSelect,
            Expand = nestedExpand,
            Count = nestedCount,
            Filter = nestedFilter,
            OrderBy = nestedOrderBy,
            NestedPlan = nestedPlan
        };
    }

    internal static List<string> SplitTopLevel(string value, char separator) =>
        Honua.Core.Queries.Filters.ODataQueryTokenizer.SplitTopLevel(value, separator);
}

internal readonly record struct StaQueryPlanResult(StaQueryPlan? Plan, int StatusCode, string? Error)
{
    public bool IsSuccess => Plan is not null;

    public static StaQueryPlanResult Success(StaQueryPlan plan) => new(plan, 200, null);

    public static StaQueryPlanResult BadRequest(string error) => new(null, 400, error);

    public static StaQueryPlanResult NotImplemented(string error) => new(null, 501, error);
}
