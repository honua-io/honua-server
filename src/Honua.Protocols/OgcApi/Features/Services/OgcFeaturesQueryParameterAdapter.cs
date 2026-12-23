// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Linq;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal readonly record struct OgcFeaturesQueryParameters
{
    public required HttpRequest Request { get; init; }

    public IReadOnlyDictionary<string, string>? FieldAliases { get; init; }

    public string? Filter { get; init; }

    public int? Limit { get; init; }

    public int? Offset { get; init; }

    public long? Cursor { get; init; }

    public string? Bbox { get; init; }

    public string? Datetime { get; init; }

    public string? Ids { get; init; }

    public string? Properties { get; init; }

    public string? Sortby { get; init; }

    public string? Crs { get; init; }

    public string? F { get; init; }
}

internal sealed class OgcFeaturesQueryParameterAdapter(
    OgcFilterProcessor filterProcessor,
    ICommonQueryValidator queryValidator,
    IFilterExpressionTranslator filterExpressionTranslator,
    ILogger<OgcFeaturesQueryParameterAdapter> logger) : IQueryParameterAdapter<OgcFeaturesQueryParameters>
{
    private static readonly ImmutableHashSet<string> SortByCoreFields = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        FieldNames.ObjectId,
        "object_id",
        "id",
        "created_at",
        "updated_at");

    private readonly OgcFilterProcessor _filterProcessor = filterProcessor
        ?? throw new ArgumentNullException(nameof(filterProcessor));
    private readonly ICommonQueryValidator _queryValidator = queryValidator
        ?? throw new ArgumentNullException(nameof(queryValidator));
    private readonly IFilterExpressionTranslator _filterExpressionTranslator = filterExpressionTranslator
        ?? throw new ArgumentNullException(nameof(filterExpressionTranslator));
    private readonly ILogger<OgcFeaturesQueryParameterAdapter> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    public string ProtocolName => "OGC-API-Features";

    public ProtocolLimits DefaultLimits => ProtocolLimits.OgcFeatures;

    public async Task<QueryAdapterResult> ConvertAsync(
        OgcFeaturesQueryParameters parameters,
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
    {
        var fieldAliases = parameters.FieldAliases;
        // Fields the caller's masks withhold are left out like hidden fields, so a filter naming one reads as unknown.
        // Resolved outside the validation boundary so a refused layer answers 403, not a malformed-query 400.
        var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(
            parameters.Request.HttpContext, resource, cancellationToken).ConfigureAwait(false);
        try
        {
            var allowedCoreFields = SortByCoreFields.Except(callerResource.SchemaFields
                .Where(field => field.Hidden).Select(field => field.Name));
            var visibleResource = callerResource with
            {
                SchemaFields = callerResource.SchemaFields.Where(field => !field.Hidden).ToArray()
            };
            var filterResult = await _filterProcessor.ProcessFiltersAsync(
                BuildFilterRequest(parameters, visibleResource, fieldAliases),
                cancellationToken);
            if (!filterResult.IsSuccess)
            {
                return QueryAdapterResult.Failure(filterResult.ErrorMessage ?? "Invalid query parameters.");
            }

            var maxOffset = _queryValidator.QueryLimits.MaxOffset;
            if (ValidateCursorCombination(parameters) is { } cursorConflict) return QueryAdapterResult.Failure(cursorConflict);
            if (parameters.Offset > maxOffset)
            {
                return QueryAdapterResult.Failure(
                    $"offset cannot exceed {maxOffset} (Limits:Query:MaxOffset). " +
                    "Narrow the request with bbox, datetime or filter, or export the collection to read every feature.");
            }

            // OGC API - Features Part 1 /req/core/fc-limit-definition (d): over-maximum limits
            // must be clamped to the server maximum, not rejected with 400.

            var paginationResult = _queryValidator.ValidateAndNormalizePagination(
                parameters.Offset,
                parameters.Limit,
                PaginationValidationOptions.OgcFeatures);
            if (!paginationResult.IsValid)
            {
                return QueryAdapterResult.Failure(paginationResult.ErrorMessage ?? "Invalid paging parameters.");
            }

            if (!OgcFeatureIdentifierResolver.TryCreateIdsFilter(
                    parameters.Ids,
                    resource,
                    _filterExpressionTranslator,
                    out var objectIds,
                    out var idsSqlFilter,
                    out var idsError))
            {
                return QueryAdapterResult.Failure(idsError ?? "Invalid ids parameter.");
            }

            var propertiesResult = ParseProperties(new PropertiesParseInput(parameters.Properties, visibleResource, fieldAliases));
            var sortByResult = ParseSortBy(BuildSortByInput(parameters.Sortby, visibleResource, (allowedCoreFields, fieldAliases)));
            if (propertiesResult.Error is not null || sortByResult.Error is not null)
            {
                return QueryAdapterResult.Failure(propertiesResult.Error ?? sortByResult.Error!);
            }

            var selectedProperties = propertiesResult.Value;
            var orderBy = sortByResult.Value;

            var (queryFilter, cursorError) = BuildCombinedQueryFilter(filterResult.SqlFilter, idsSqlFilter, (parameters.Cursor, resource));
            if (cursorError is not null) return QueryAdapterResult.Failure(cursorError);

            var metadata = new Dictionary<string, object>
            {
                ["f"] = parameters.F ?? "json",
                ["crsUri"] = filterResult.CrsDefinition.Uri,
                ["axisOrder"] = filterResult.CrsDefinition.AxisOrder,
                ["includeNullGeometry"] = filterResult.IncludeNullGeometry
            };

            var unifiedQuery = new UnifiedQuery
            {
                Filter = queryFilter,
                SpatialFilter = filterResult.SpatialFilter,
                TemporalFilter = filterResult.TemporalFilter,
                ObjectIds = objectIds,
                OutFields = selectedProperties,
                Offset = paginationResult.Value!.Offset,
                Limit = paginationResult.Value.Limit,
                OrderBy = orderBy,
                OutputCrs = QueryCrs.Create(
                    filterResult.CrsDefinition.Srid,
                    filterResult.CrsDefinition.AxisOrder,
                    filterResult.CrsDefinition.Uri),
                Hints = QueryHints.Create(
                    preferStreaming: paginationResult.Value.Limit > 200,
                    enableCaching: true,
                    requireExactCount: true),
                Extensions = ImmutableDictionary<string, object>.Empty
                    .Add("includeNullGeometry", filterResult.IncludeNullGeometry)
            };

            return QueryAdapterResult.Success(unifiedQuery, metadata);
        }
        // Intentionally generic: this is the query-parameter adapter boundary between the
        // protocol layer and the shared query pipeline; any unanticipated failure must map
        // to a protocol-compliant validation failure rather than propagate as a 500.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcFeaturesPreparedAdaptersLog.QueryParameterConversionFailed(_logger, ex);
            return QueryAdapterResult.Failure("Invalid query parameters.");
        }
    }

    private static string? ValidateCursorCombination(OgcFeaturesQueryParameters parameters)
    {
        if (!parameters.Cursor.HasValue)
        {
            return null;
        }

        if (parameters.Offset is > 0)
        {
            return "cursor cannot be combined with offset.";
        }

        return !string.IsNullOrWhiteSpace(parameters.Sortby) ? "cursor cannot be combined with sortby." : null;
    }

    private (QueryFilter? Filter, string? Error) BuildCombinedQueryFilter(
        SqlFragment? filterSql,
        SqlFragment? idsSql,
        (long? Cursor, MetadataV2Object Resource) cursorTarget)
    {
        var (cursorSql, cursorError) = TranslateCursorFilter(cursorTarget.Cursor, cursorTarget.Resource);
        if (cursorError is not null)
        {
            return (null, cursorError);
        }

        var combined = SqlFragmentHelpers.CombineSqlFilters(
            SqlFragmentHelpers.CombineSqlFilters(filterSql, idsSql),
            cursorSql);
        return (combined is null ? null : QueryFilter.FromSql(combined), null);
    }

    private (SqlFragment? Filter, string? Error) TranslateCursorFilter(long? cursor, MetadataV2Object resource)
    {
        if (cursor is not { } afterObjectId)
        {
            return (null, null);
        }

        var idField = resource.FindPrimaryIdField();
        if (idField is null || idField.Type is not (MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger))
        {
            return (null, "cursor paging requires an integer primary identifier.");
        }

        var translated = _filterExpressionTranslator.Translate(
            new BinaryExpression(
                new PropertyReference(idField.Name),
                BinaryOperator.GreaterThan,
                new Literal(afterObjectId, LiteralType.Number)),
            resource);
        return (translated, null);
    }

    private readonly record struct ParameterParseResult<T>(T? Value, string? Error)
    {
        public static ParameterParseResult<T> Ok(T? value) => new(value, null);
        public static ParameterParseResult<T> Fail(string error) => new(default, error);
    }

    private readonly record struct PropertiesParseInput(
        string? RawProperties,
        MetadataV2Object Resource,
        IReadOnlyDictionary<string, string>? FieldAliases);

    private static OgcFilterRequest BuildFilterRequest(
        OgcFeaturesQueryParameters parameters,
        MetadataV2Object visibleResource,
        IReadOnlyDictionary<string, string>? fieldAliases)
        => new()
        {
            Request = parameters.Request,
            Resource = visibleResource,
            Filter = parameters.Filter,
            Bbox = parameters.Bbox,
            Datetime = parameters.Datetime,
            Crs = parameters.Crs,
            FieldAliases = fieldAliases
        };

    private static SortByParseInput BuildSortByInput(
        string? rawSortBy,
        MetadataV2Object visibleResource,
        (IReadOnlySet<string> AllowedCoreFields, IReadOnlyDictionary<string, string>? FieldAliases) context)
        => new()
        {
            RawSortBy = rawSortBy,
            Resource = visibleResource,
            AllowedCoreFields = context.AllowedCoreFields,
            FieldAliases = context.FieldAliases
        };

    private sealed class SortByParseInput
    {
        public string? RawSortBy { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required IReadOnlySet<string> AllowedCoreFields { get; init; }
        public IReadOnlyDictionary<string, string>? FieldAliases { get; init; }
    }

    private static ParameterParseResult<ImmutableArray<string>?> ParseProperties(PropertiesParseInput input)
    {
        var (rawProperties, resource, fieldAliases) = input;
        if (string.IsNullOrWhiteSpace(rawProperties) ||
            string.Equals(rawProperties.Trim(), "*", StringComparison.Ordinal))
        {
            return ParameterParseResult<ImmutableArray<string>?>.Ok(null);
        }

        if (HasEmptyCommaSeparatedToken(rawProperties))
        {
            return ParameterParseResult<ImmutableArray<string>?>.Fail("Parameter 'properties' contains an empty field name.");
        }

        var tokens = rawProperties.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return ParameterParseResult<ImmutableArray<string>?>.Fail("Parameter 'properties' must contain at least one field name.");
        }

        var exposed = OgcExposedFieldMapping.For(resource, fieldAliases);
        var selected = ImmutableArray.CreateBuilder<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in tokens)
        {
            if (!IsSimpleFieldName(token))
            {
                return ParameterParseResult<ImmutableArray<string>?>.Fail($"Invalid properties field '{token}'.");
            }

            var field = exposed.FindField(token);
            if (field is null)
            {
                return ParameterParseResult<ImmutableArray<string>?>.Fail($"Unknown properties field '{token}'.");
            }

            if (seen.Add(field.Name))
            {
                selected.Add(field.Name);
            }
        }

        return ParameterParseResult<ImmutableArray<string>?>.Ok(selected.ToImmutable());
    }

    private static ParameterParseResult<ImmutableArray<OrderByClause>?> ParseSortBy(SortByParseInput input)
    {
        var rawSortBy = input.RawSortBy;
        var resource = input.Resource;
        var allowedCoreFields = input.AllowedCoreFields;
        var fieldAliases = input.FieldAliases;
        if (string.IsNullOrWhiteSpace(rawSortBy))
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Ok(null);
        }

        if (HasEmptyCommaSeparatedToken(rawSortBy))
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail("Parameter 'sortby' contains an empty field expression.");
        }

        var tokens = rawSortBy.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail("Parameter 'sortby' must contain at least one field expression.");
        }

        var normalized = new List<string>(tokens.Length);
        var exposed = OgcExposedFieldMapping.For(resource, fieldAliases);
        for (var tokenIndex = 0; tokenIndex < tokens.Length; tokenIndex++)
        {
            var token = tokens[tokenIndex].Trim();
            if (token.Length == 0)
            {
                return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail("Invalid sortby expression.");
            }

            var ascending = true;
            if (token[0] is '+' or '-')
            {
                ascending = token[0] != '-';
                token = token[1..].Trim();
            }

            if (token.Length == 0)
            {
                return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail("Invalid sortby expression.");
            }

            if (!IsSimpleFieldName(token))
            {
                return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail($"Invalid sortby field '{token}'.");
            }

            var physical = exposed.ResolvePhysicalName(token) ?? token;
            normalized.Add(ascending ? physical : $@"{physical} DESC");
        }

        try
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Ok(
                OrderByParsing.ParseFeatureServerOrderBy(
                    string.Join(",", normalized),
                    resource,
                    allowedCoreFields));
        }
        catch (InvalidOperationException ex)
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail(
                ex.Message.Replace("orderByFields", "sortby", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static bool IsSimpleFieldName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsLetterOrDigit(ch) && ch != '_' &&
                (i == 0 || ch is not (':' or '.' or '-')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasEmptyCommaSeparatedToken(string value)
        => value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
}
