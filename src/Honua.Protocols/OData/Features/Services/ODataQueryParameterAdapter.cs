// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.OData.Services;

internal readonly record struct ODataQueryParameters
{
    public string? Filter { get; init; }

    public string? OrderBy { get; init; }

    public int? Top { get; init; }

    public int? Skip { get; init; }

    public string? Select { get; init; }

    public string? Expand { get; init; }

    public bool? Count { get; init; }

    public string? Compute { get; init; }

    public string? Format { get; init; }
}

internal sealed class ODataQueryParameterAdapter(
    IFilterExpressionService filterExpressionService,
    IOptions<ODataOptions> odataOptions,
    ILogger<ODataQueryParameterAdapter> logger) : IQueryParameterAdapter<ODataQueryParameters>
{
    private readonly IFilterExpressionService _filterExpressionService = filterExpressionService
        ?? throw new ArgumentNullException(nameof(filterExpressionService));
    private readonly int _maxPageSize = (odataOptions ?? throw new ArgumentNullException(nameof(odataOptions))).Value.MaxPageSize;
    private readonly ILogger<ODataQueryParameterAdapter> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    public string ProtocolName => "OData";

    public ProtocolLimits DefaultLimits => ProtocolLimits.OData;

    public Task<QueryAdapterResult> ConvertAsync(
        ODataQueryParameters parameters,
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            QueryFilter? filter = null;
            if (!string.IsNullOrWhiteSpace(parameters.Filter))
            {
                var parseResult = _filterExpressionService.ParseAndNormalize(
                    FilterLanguage.OData,
                    parameters.Filter,
                    resource.WithoutHiddenSchemaFields());
                if (!parseResult.IsSuccess || parseResult.Expression == null)
                {
                    return Task.FromResult(QueryAdapterResult.Failure(
                        parseResult.ErrorMessage ?? "Invalid OData filter expression."));
                }

                filter = QueryFilter.FromExpression(
                    parseResult.Expression,
                    new FilterSource(parameters.Filter, FilterLanguage.OData, ProtocolName));
            }

            if (ValidateComputeAliases(parameters.Compute, resource) is { } computeError)
            {
                return Task.FromResult(QueryAdapterResult.Failure(computeError));
            }

            var outFields = ResolveSelectedFieldsV2(
                parameters.Select,
                parameters.Expand,
                parameters.Compute,
                resource,
                out var selectError);
            if (selectError != null)
            {
                return Task.FromResult(QueryAdapterResult.Failure(selectError));
            }

            var orderBy = ParseOrderByV2(parameters.OrderBy, resource);

            var metadata = new Dictionary<string, object>
            {
                ["format"] = parameters.Format ?? "application/json",
                ["count"] = parameters.Count ?? false
            };

            if (!string.IsNullOrWhiteSpace(parameters.Expand))
            {
                metadata["expand"] = parameters.Expand;
            }

            if (!string.IsNullOrWhiteSpace(parameters.Compute))
            {
                metadata["compute"] = parameters.Compute;
            }

            // Clamp the effective page size to the configured server-driven paging cap
            // (OData:MaxPageSize). A very large $top on an ad hoc spatial query
            // (geo.intersects + $select) otherwise forces Postgres into a pathological
            // plan for the huge LIMIT and the request hangs past the budget.
            // The streaming handler emits an @odata.nextLink carrying this clamped page
            // size so clients page through the remaining rows. A null $top keeps null
            // (the downstream paging layer applies its own default and clamp).
            var effectiveLimit = parameters.Top.HasValue
                ? Math.Min(parameters.Top.Value, _maxPageSize)
                : (int?)null;

            var unifiedQuery = new UnifiedQuery
            {
                Filter = filter,
                OutFields = outFields,
                Offset = parameters.Skip,
                Limit = effectiveLimit,
                OrderBy = orderBy,
                Hints = QueryHints.Create(
                    preferStreaming: (parameters.Top ?? DefaultLimits.DefaultResultCount) > DefaultLimits.DefaultResultCount,
                    enableCaching: string.IsNullOrWhiteSpace(parameters.Expand),
                    requireExactCount: parameters.Count == true)
            };

            return Task.FromResult(QueryAdapterResult.Success(unifiedQuery, metadata));
        }
        catch (ArgumentException ex)
        {
            ODataPreparedAdaptersLog.InvalidQueryParameters(_logger, ex);
            return Task.FromResult(QueryAdapterResult.Failure(ex.Message));
        }
        // Intentional broad catch: parameter-adaptation boundary; already logged
        // (QueryParameterConversionFailed) and mapped to an adapter failure result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ODataPreparedAdaptersLog.QueryParameterConversionFailed(_logger, ex);
            return Task.FromResult(QueryAdapterResult.Failure("Invalid OData query parameters."));
        }
    }

    private static ImmutableArray<string>? ResolveSelectedFieldsV2(
        string? select,
        string? expand,
        string? compute,
        MetadataV2Object resource,
        out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(select) || string.Equals(select.Trim(), "*", StringComparison.Ordinal))
        {
            return null;
        }

        var availableFields = resource.VisibleSchemaFields().ToDictionary(
            field => field.Name,
            StringComparer.OrdinalIgnoreCase);
        var allowedVirtualSelections = GetAllowedVirtualSelections(expand, compute);
        var builder = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var segment in select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                continue;
            }

            if (allowedVirtualSelections.Contains(segment))
            {
                AddComputeDependencyFields(segment, compute, (availableFields, seen, builder));
                continue;
            }

            if (!availableFields.TryGetValue(segment, out var field))
            {
                error = $"Unknown field in $select: {segment}";
                return null;
            }

            if (seen.Add(field.Name))
            {
                builder.Add(field.Name);
            }
        }

        return builder.Count == 0 ? ImmutableArray<string>.Empty : builder.ToImmutable();
    }

    private static string? ValidateComputeAliases(string? compute, MetadataV2Object resource)
    {
        if (string.IsNullOrWhiteSpace(compute))
        {
            return null;
        }

        if (!ODataComputeService.TryParse(compute, out var expressions, out var parseError))
        {
            return parseError;
        }

        return ODataComputeService.ValidateAliasesAgainstResource(expressions, resource);
    }

    private static void AddComputeDependencyFields(
        string selectedName,
        string? compute,
        (Dictionary<string, MetadataV2Field> AvailableFields, HashSet<string> Seen, ImmutableArray<string>.Builder Builder) target)
    {
        if (string.IsNullOrWhiteSpace(compute) || !ODataComputeService.TryParse(compute, out var expressions, out _))
        {
            return;
        }

        foreach (var expr in expressions.Where(e => e.Alias.Equals(selectedName, StringComparison.OrdinalIgnoreCase)))
        {
            if (target.AvailableFields.TryGetValue(expr.LeftOperand, out var leftField) && target.Seen.Add(leftField.Name))
            {
                target.Builder.Add(leftField.Name);
            }

            if (expr.HasOperator && !expr.RightIsLiteral &&
                target.AvailableFields.TryGetValue(expr.RightOperand, out var rightField) && target.Seen.Add(rightField.Name))
            {
                target.Builder.Add(rightField.Name);
            }
        }
    }

    private static ImmutableArray<OrderByClause>? ParseOrderByV2(string? orderBy, MetadataV2Object resource)
    {
        if (string.IsNullOrWhiteSpace(orderBy))
        {
            return null;
        }

        if (RequestedSort.ExceedsMaxTerms(orderBy))
        {
            throw new ArgumentException(RequestedSort.TooManyTermsMessage("$orderby"));
        }

        var clauses = new List<OrderByClause>();
        var schemaFields = resource.VisibleSchemaFields().ToDictionary(
            field => field.Name,
            StringComparer.OrdinalIgnoreCase);
        var hiddenFields = resource.HiddenSchemaFieldNames();

        // Not rewritten as `.Select(...)`: beyond mapping rawField -> trimmed, this loop
        // validates syntax and throws ArgumentException per-segment, and conditionally
        // appends to `clauses` - a LINQ projection would obscure the early-exit validation
        // and per-item side effects rather than simplify them.
        foreach (var trimmed in (orderBy.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(rawField => rawField.Trim()))
        {
            if (trimmed.Length == 0)
            {
                continue;
            }

            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Length > 2)
            {
                throw new ArgumentException("Invalid $orderby expression.");
            }

            var field = parts[0];
            if (!IsValidODataFieldName(field))
            {
                throw new ArgumentException($"Invalid field name in $orderby: {field}");
            }

            if (hiddenFields.Contains(field))
            {
                throw new ArgumentException($"Unknown order by fields: {field}");
            }

            var ascending = true;
            if (parts.Length > 1)
            {
                if (parts[1].Equals("DESC", StringComparison.OrdinalIgnoreCase))
                {
                    ascending = false;
                }
                else if (!parts[1].Equals("ASC", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException(
                        $"Invalid sort direction in $orderby: {parts[1]}. Use 'asc' or 'desc'.");
                }
            }

            // v2Field is guaranteed non-null when TryGetValue returns true (the ternary
            // condition), so the null-forgiving operator here is safe; the `v2Field?.Type`
            // access below is a separate, already-null-safe access to the same variable.
            var resolvedField = schemaFields.TryGetValue(field, out var v2Field) ? v2Field!.Name : field;
            // Pass the schema-declared field type so the SQL builder emits a typed cast
            // ($orderby=population desc on an integer column must sort numerically, not
            // lexically — otherwise "20" < "3" via the default TEXT-based attribute path).
            //
            // OData v4.01 Protocol §11.2.6.2: null values come before non-null values
            // when ascending and after them when descending — the inverse of the
            // PostgreSQL defaults. Request the placement explicitly; other protocol
            // adapters leave NullOrdering.Default so their ordering is unchanged.
            clauses.Add(new OrderByClause(resolvedField, ascending, v2Field?.Type)
            {
                NullOrdering = ascending ? NullOrdering.NullsFirst : NullOrdering.NullsLast
            });
        }

        return clauses.Count == 0 ? null : clauses.ToImmutableArray();
    }

    private static bool IsValidODataFieldName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        var first = fieldName[0];
        if (!(char.IsLetter(first) || first == '_'))
        {
            return false;
        }

        for (var i = 1; i < fieldName.Length; i++)
        {
            var ch = fieldName[i];
            if (!(char.IsLetterOrDigit(ch) || ch == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> GetAllowedVirtualSelections(string? expand, string? compute)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ObjectId",
            "LayerId",
            "Geometry"
        };

        if (!string.IsNullOrWhiteSpace(expand))
        {
            AddExpandedVirtualSelections(expand, allowed);
        }

        if (!string.IsNullOrWhiteSpace(compute))
        {
            AddComputedVirtualSelections(compute, allowed);
        }

        return allowed;
    }

    private static void AddExpandedVirtualSelections(string expand, HashSet<string> allowed)
    {
        foreach (var segment in ODataContextSelection.SplitTopLevel(expand))
        {
            var trimmed = segment.Trim();
            var optionIndex = trimmed.IndexOf('(');
            var name = optionIndex < 0 ? trimmed : trimmed[..optionIndex].Trim();
            if (name.Length > 0)
            {
                allowed.Add(name);
            }
        }
    }

    private static void AddComputedVirtualSelections(string compute, HashSet<string> allowed)
    {
        foreach (var segment in compute.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var aliasIndex = segment.LastIndexOf(" as ", StringComparison.OrdinalIgnoreCase);
            if (aliasIndex < 0)
            {
                continue;
            }

            var alias = segment[(aliasIndex + 4)..].Trim();
            if (!string.IsNullOrWhiteSpace(alias))
            {
                allowed.Add(alias);
            }
        }
    }
}
