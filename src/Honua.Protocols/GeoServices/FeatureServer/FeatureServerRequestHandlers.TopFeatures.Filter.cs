// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static bool TryParseTopFilter(string json, out TopFilter topFilter, out string? error)
    {
        topFilter = default;
        error = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "topFilter must be a JSON object.";
                return false;
            }

            var groupByFieldsStr = FeatureServerJsonMembers.ReadString(root, "groupByFields");
            if (string.IsNullOrWhiteSpace(groupByFieldsStr))
            {
                error = "topFilter.groupByFields is required and must be a non-empty comma-separated string.";
                return false;
            }

            var groupByFields = ParseNonEmptyFieldList(groupByFieldsStr);
            if (groupByFields is null)
            {
                error = "topFilter.groupByFields must not contain empty entries.";
                return false;
            }

            // topCount (required)
            if (FeatureServerJsonMembers.ReadInt32(root, "topCount") is not { } topCount)
            {
                error = "topFilter.topCount is required and must be a positive integer.";
                return false;
            }

            if (topCount <= 0)
            {
                error = "topFilter.topCount must be a positive integer.";
                return false;
            }

            var orderByFieldsStr = FeatureServerJsonMembers.ReadString(root, "orderByFields");
            if (string.IsNullOrWhiteSpace(orderByFieldsStr))
            {
                error = "topFilter.orderByFields is required and must be a non-empty comma-separated string.";
                return false;
            }

            if (RequestedSort.ExceedsMaxTerms(orderByFieldsStr))
            {
                error = RequestedSort.TooManyTermsMessage("topFilter.orderByFields");
                return false;
            }

            var (orderByFields, orderByError) = ParseOrderByFields(orderByFieldsStr);
            if (orderByFields is null)
            {
                error = orderByError;
                return false;
            }

            topFilter = new TopFilter
            {
                GroupByFields = groupByFields.Value,
                TopCount = topCount,
                OrderByFields = orderByFields.Value
            };
            return true;
        }
        catch (JsonException)
        {
            error = "topFilter is not valid JSON.";
            return false;
        }
    }

    // topFilter groups and orders only by fields the layer publishes and does not hide; a hidden
    // field is answered like an undeclared one.
    private static string? FirstUnavailableTopFilterField(MetadataV2Object resource, TopFilter topFilter)
        => topFilter.GroupByFields
            .Concat(topFilter.OrderByFields.Select(clause => clause.Field))
            .FirstOrDefault(field => resource.FindVisibleSchemaField(field) is null &&
                (!CallerOrderByFields.AllowedCoreOrderByFields.Contains(field) || resource.IsHiddenSchemaField(field)));

    private static TopFilter BindToSchemaFields(MetadataV2Object resource, TopFilter topFilter)
        => topFilter with
        {
            GroupByFields = [.. topFilter.GroupByFields.Select(name => resource.FindVisibleSchemaField(name)?.Name ?? name)],
            OrderByFields = [.. topFilter.OrderByFields.Select(clause => resource.FindVisibleSchemaField(clause.Field) is { } field
                ? clause with { Field = field.Name, FieldType = field.Type }
                : clause)]
        };

    private static ImmutableArray<string>? ParseNonEmptyFieldList(string raw)
    {
        var items = raw.Split(',').Select(static part => part.Trim()).ToArray();
        return items.All(static item => item.Length > 0) ? [.. items] : null;
    }

    private static (ImmutableArray<OrderByClause>? Clauses, string? Error) ParseOrderByFields(string orderByFieldsStr)
    {
        var builder = ImmutableArray.CreateBuilder<OrderByClause>();
        foreach (var part in orderByFieldsStr.Split(','))
        {
            var (clause, error) = ParseOrderByClause(part);
            if (clause is null)
            {
                return (null, error);
            }

            builder.Add(clause.Value);
        }

        return (builder.ToImmutable(), null);
    }

    private static (OrderByClause? Clause, string? Error) ParseOrderByClause(string rawClause)
    {
        var tokens = rawClause.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length switch
        {
            0 => (null, "topFilter.orderByFields must not contain empty clauses."),
            1 => (new OrderByClause(tokens[0], true), null),
            2 when string.Equals(tokens[1], "asc", StringComparison.OrdinalIgnoreCase) => (new OrderByClause(tokens[0], true), null),
            2 when string.Equals(tokens[1], "desc", StringComparison.OrdinalIgnoreCase) => (new OrderByClause(tokens[0], false), null),
            2 => (null, $"Invalid sort direction '{tokens[1]}' in topFilter.orderByFields. Expected ASC or DESC."),
            _ => (null, "Each topFilter.orderByFields clause must have a field name and an optional ASC or DESC direction.")
        };
    }
}
