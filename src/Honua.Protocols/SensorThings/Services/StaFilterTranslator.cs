// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Query;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.SensorThings.Services;

internal readonly record struct StaFilterTranslation(
    bool IsSuccess,
    string? Sql,
    IReadOnlyList<object?> Parameters,
    string? Error)
{
    public static StaFilterTranslation Empty { get; } =
        new(true, null, Array.Empty<object?>(), null);

    public static StaFilterTranslation Success(string sql, IReadOnlyList<object?> parameters) =>
        new(true, sql, parameters, null);

    public static StaFilterTranslation Failure(string error) =>
        new(false, null, Array.Empty<object?>(), error);
}

internal sealed class StaFilterTranslator
{
    private readonly IFilterExpressionService _filterExpressionService;
    private readonly ISensorThingsEntityStore? _entityStore;

    public StaFilterTranslator(IFilterExpressionService filterExpressionService, ISensorThingsEntityStore? entityStore = null)
    {
        _filterExpressionService = filterExpressionService
            ?? throw new ArgumentNullException(nameof(filterExpressionService));
        _entityStore = entityStore;
    }

    public StaFilterTranslation Translate(StaEntitySchema schema, string? filter)
    {
        ArgumentNullException.ThrowIfNull(schema);

        if (string.IsNullOrWhiteSpace(filter))
        {
            return StaFilterTranslation.Empty;
        }

        var parseResult = _filterExpressionService.Parse(FilterLanguage.OData, filter);
        if (!parseResult.IsSuccess || parseResult.Expression is null)
        {
            return StaFilterTranslation.Failure(parseResult.ErrorMessage ?? "Invalid $filter expression.");
        }

        if (_entityStore is null)
        {
            return StaFilterTranslation.Failure("Entity store filter translation is unavailable.");
        }

        try
        {
            var translated = _entityStore.TranslateFilter(schema.EntitySet, parseResult.Expression);
            return StaFilterTranslation.Success(translated.Sql, translated.Parameters);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or SensorThingsValidationException)
        {
            return StaFilterTranslation.Failure(ex.Message);
        }
    }

    public static StaFilterTranslation TranslateOrderBy(StaEntitySchema schema, string? orderBy)
    {
        ArgumentNullException.ThrowIfNull(schema);

        if (string.IsNullOrWhiteSpace(orderBy))
        {
            return StaFilterTranslation.Success(schema.DefaultOrderBySql, Array.Empty<object?>());
        }

        if (RequestedSort.ExceedsMaxTerms(orderBy))
        {
            return StaFilterTranslation.Failure(RequestedSort.TooManyTermsMessage("$orderby"));
        }

        var terms = new List<string>();
        foreach (var rawTerm in orderBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawTerm.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length is 0 or > 2)
            {
                return StaFilterTranslation.Failure(
                    $"'{rawTerm}' is not a valid $orderby term. Expected '<property> [asc|desc]'.");
            }

            var direction = "ASC";
            if (parts.Length == 2)
            {
                if (string.Equals(parts[1], "desc", StringComparison.OrdinalIgnoreCase))
                {
                    direction = "DESC";
                }
                else if (!string.Equals(parts[1], "asc", StringComparison.OrdinalIgnoreCase))
                {
                    return StaFilterTranslation.Failure(
                        $"'{parts[1]}' is not a valid $orderby direction. Expected 'asc' or 'desc'.");
                }
            }

            if (!schema.TryGetProperty(parts[0], out var property))
            {
                return StaFilterTranslation.Failure(
                    $"Property '{parts[0]}' is not orderable on {schema.EntitySet}. Allowed: {schema.PropertyList}.");
            }

            terms.Add($"{property.Column} {direction} {(direction == "ASC" ? "NULLS FIRST" : "NULLS LAST")}");
        }

        // The default clause is the tiebreaker, not a replacement: ordering by a non-unique
        // property (result, name) is otherwise not deterministic across pages.
        terms.Add(schema.DefaultOrderBySql);
        return StaFilterTranslation.Success(string.Join(", ", terms), Array.Empty<object?>());
    }

    public StaFilterTranslation TranslateOrderExpressions(StaEntitySchema schema, string? orderBy)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (_entityStore is null || string.IsNullOrWhiteSpace(orderBy))
        {
            return TranslateOrderBy(schema, orderBy);
        }

        if (RequestedSort.ExceedsMaxTerms(orderBy))
        {
            return StaFilterTranslation.Failure(RequestedSort.TooManyTermsMessage("$orderby"));
        }

        try
        {
            return TranslateOrderTerms(schema, orderBy);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or SensorThingsValidationException)
        {
            return StaFilterTranslation.Failure(ex.Message);
        }
    }

    private StaFilterTranslation TranslateOrderTerms(StaEntitySchema schema, string orderBy)
    {
        var terms = new List<string>();
        var parameters = new List<object?>();
        foreach (var rawTerm in StaQueryPlan.SplitTopLevel(orderBy, ','))
        {
            if (terms.Count >= RequestedSort.MaxTerms)
            {
                return StaFilterTranslation.Failure(RequestedSort.TooManyTermsMessage("$orderby"));
            }

            var translated = TranslateSingleOrderTerm(schema.EntitySet, rawTerm, parameters.Count);
            if (!translated.IsSuccess || translated.Sql is null) return translated;
            terms.Add(translated.Sql);
            parameters.AddRange(translated.Parameters);
        }

        if (terms.Count == 0)
        {
            return StaFilterTranslation.Failure("$orderby requires a primitive expression.");
        }

        terms.Add(schema.DefaultOrderBySql);
        return StaFilterTranslation.Success(string.Join(", ", terms), parameters);
    }

    private StaFilterTranslation TranslateSingleOrderTerm(string entitySet, string rawTerm, int parameterOffset)
    {
        var expression = rawTerm.Trim();
        var descending = expression.EndsWith(" desc", StringComparison.OrdinalIgnoreCase);
        if (descending || expression.EndsWith(" asc", StringComparison.OrdinalIgnoreCase))
        {
            expression = expression[..expression.LastIndexOf(' ')].TrimEnd();
        }

        // $orderby accepts a bare property. The shared filter parse rejects that
        // shape because a $filter must be a boolean predicate.
        var parsed = _filterExpressionService.ParseOrderExpression(FilterLanguage.OData, expression);
        if (!parsed.IsSuccess || parsed.Expression is null)
        {
            return StaFilterTranslation.Failure(parsed.ErrorMessage ?? "Invalid $orderby expression.");
        }

        var fragment = _entityStore!.TranslateOrderExpression(entitySet, parsed.Expression);
        var sql = SqlFragmentHelpers.RenumberSqlFragmentParameters(fragment.Sql, parameterOffset)
            + (descending ? " DESC NULLS LAST" : " ASC NULLS FIRST");
        return StaFilterTranslation.Success(sql, fragment.Parameters);
    }
}
