// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Linq;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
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

    public IReadOnlySet<string>? SqlQueryParameterNames { get; init; }
}

internal sealed class OgcFeaturesQueryInput
{
    private OgcFeaturesQueryInput(
        OgcFeaturesQueryParameters parameters,
        MetadataV2Object resource,
        MetadataV2Object callerResource)
    {
        Parameters = parameters;
        Resource = resource;
        CallerResource = callerResource;
        ExposedFields = OgcExposedFieldMapping.For(callerResource, parameters.FieldAliases);
    }

    public OgcFeaturesQueryParameters Parameters { get; }
    public MetadataV2Object Resource { get; }
    public MetadataV2Object CallerResource { get; }
    public OgcExposedFieldMapping ExposedFields { get; }

    public static OgcFeaturesQueryInput FromRegisteredQuery(
        OgcFeaturesQueryParameters parameters, FeatureProviderQueryRouter.RegisteredQuery query)
        => new(parameters, query.Resource, query.CallerResource);

    public OgcFeaturesQueryInput WithSqlQueryParameterNames(IReadOnlySet<string>? parameterNames)
        => parameterNames is null
            ? this
            : new(Parameters with { SqlQueryParameterNames = parameterNames }, Resource, CallerResource);

    public static async ValueTask<OgcFeaturesQueryInput> ResolveAsync(
        OgcFeaturesQueryParameters parameters,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        // A refused layer must reach the 403 handler before query validation maps failures to 400.
        var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(
            parameters.Request.HttpContext, resource, cancellationToken).ConfigureAwait(false);
        return new OgcFeaturesQueryInput(parameters, resource, callerResource);
    }

    public Task<QueryAdapterResult> ConvertAsync(
        IQueryParameterAdapter<OgcFeaturesQueryParameters> adapter, CancellationToken cancellationToken)
        => ConvertAsync(adapter, null, cancellationToken);

    public Task<QueryAdapterResult> ConvertAsync(
        IQueryParameterAdapter<OgcFeaturesQueryParameters> adapter,
        MetadataV2StorageBinding? sortBinding,
        CancellationToken cancellationToken)
        => adapter is OgcFeaturesQueryParameterAdapter builtIn
            ? builtIn.ConvertWithSchemaAsync(this, sortBinding, cancellationToken)
            : adapter.ConvertAsync(Parameters, Resource, cancellationToken);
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
        var input = await OgcFeaturesQueryInput.ResolveAsync(parameters, resource, cancellationToken).ConfigureAwait(false);
        return await ConvertWithSchemaAsync(input, null, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<QueryAdapterResult> ConvertWithSchemaAsync(
        OgcFeaturesQueryInput input, MetadataV2StorageBinding? sortBinding, CancellationToken cancellationToken)
    {
        var parameters = input.Parameters;
        var callerResource = input.CallerResource;
        try
        {
            var visibleResource = callerResource.SchemaFields.Any(static field => field.Hidden)
                ? callerResource with { SchemaFields = callerResource.SchemaFields.Where(static field => !field.Hidden).ToArray() }
                : callerResource;
            var filterResult = await _filterProcessor.ProcessFiltersAsync(
                BuildFilterRequest(input, visibleResource),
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
                    input.Resource,
                    _filterExpressionTranslator,
                    out var objectIds,
                    out var idsSqlFilter,
                    out var idsError))
            {
                return QueryAdapterResult.Failure(idsError ?? "Invalid ids parameter.");
            }

            var propertiesResult = ParseProperties(parameters.Properties, input.ExposedFields);
            if (propertiesResult.Error is not null)
            {
                return QueryAdapterResult.Failure(propertiesResult.Error);
            }

            var sortByResult = ParseSortBy(parameters.Sortby, new SortSchema(input, visibleResource, sortBinding));
            if (sortByResult.Error is not null)
            {
                return QueryAdapterResult.Failure(sortByResult.Error);
            }

            var (queryFilter, cursorError) = BuildCombinedQueryFilter(filterResult.SqlFilter, idsSqlFilter, (parameters.Cursor, input.Resource));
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
                OutFields = propertiesResult.Value,
                Offset = paginationResult.Value!.Offset,
                Limit = paginationResult.Value.Limit,
                OrderBy = sortByResult.Value,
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

    private static OgcFilterRequest BuildFilterRequest(OgcFeaturesQueryInput input, MetadataV2Object visibleResource)
        => new()
        {
            Request = input.Parameters.Request,
            Resource = visibleResource,
            Filter = input.Parameters.Filter,
            Bbox = input.Parameters.Bbox,
            Datetime = input.Parameters.Datetime,
            Crs = input.Parameters.Crs,
            ExposedFields = input.ExposedFields,
            SqlQueryParameterNames = input.Parameters.SqlQueryParameterNames
        };

    private static ParameterParseResult<ImmutableArray<string>?> ParseProperties(
        string? rawProperties, OgcExposedFieldMapping exposed)
    {
        if (string.IsNullOrWhiteSpace(rawProperties) ||
            string.Equals(rawProperties.Trim(), "*", StringComparison.Ordinal))
        {
            return ParameterParseResult<ImmutableArray<string>?>.Ok(null);
        }

        var tokens = rawProperties.Split(',', StringSplitOptions.TrimEntries);
        if (Array.IndexOf(tokens, string.Empty) >= 0)
        {
            return ParameterParseResult<ImmutableArray<string>?>.Fail("Parameter 'properties' contains an empty field name.");
        }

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

    private readonly record struct SortSchema(
        OgcFeaturesQueryInput Input, MetadataV2Object Visible, MetadataV2StorageBinding? Binding);

    private static ParameterParseResult<ImmutableArray<OrderByClause>?> ParseSortBy(string? rawSortBy, SortSchema schema)
    {
        if (string.IsNullOrWhiteSpace(rawSortBy))
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Ok(null);
        }

        if (RequestedSort.ExceedsMaxTerms(rawSortBy))
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail(RequestedSort.TooManyTermsMessage("sortby"));
        }

        var tokens = rawSortBy.Split(',', StringSplitOptions.TrimEntries);
        if (Array.IndexOf(tokens, string.Empty) >= 0)
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail("Parameter 'sortby' contains an empty field expression.");
        }

        for (var i = 0; i < tokens.Length; i++)
        {
            var normalized = NormalizeSortToken(tokens[i], schema);
            if (normalized.Error is not null)
            {
                return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail(normalized.Error);
            }

            tokens[i] = normalized.Value!;
        }

        try
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Ok(
                OrderByParsing.ParseFeatureServerOrderBy(string.Join(",", tokens), schema.Visible, SortByCoreFields));
        }
        catch (InvalidOperationException ex)
        {
            return ParameterParseResult<ImmutableArray<OrderByClause>?>.Fail(
                ex.Message.Replace("orderByFields", "sortby", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static ParameterParseResult<string> NormalizeSortToken(string expression, SortSchema schema)
    {
        var token = expression[0] is '+' or '-' ? expression[1..].Trim() : expression;
        if (token.Length == 0)
        {
            return ParameterParseResult<string>.Fail("Invalid sortby expression.");
        }

        if (!IsSimpleFieldName(token))
        {
            return ParameterParseResult<string>.Fail($"Invalid sortby field '{token}'.");
        }

        var field = ResolveSortName(token, schema);
        if (field is null || !IsSimpleFieldName(field))
        {
            return ParameterParseResult<string>.Fail($"Unknown sortby value: {token}");
        }

        return ParameterParseResult<string>.Ok(expression[0] == '-' ? $"{field} DESC" : field);
    }

    // Computed values only exist during response projection, after the provider has sorted and paged.
    private static string? SortableFieldName(MetadataV2Field field)
        => field.Hidden || OgcExposedFieldMapping.IsComputed(field) ? null : field.Name;

    private static string? ResolveSortName(string token, SortSchema schema)
    {
        var field = schema.Input.ExposedFields.FindField(token);
        var name = field?.Name ?? token;
        if (!SortByCoreFields.Contains(name))
        {
            return field is null ? null : SortableFieldName(field);
        }

        // An explicit field owns its spelling, even when hidden. Never reinterpret it as an alias.
        var caller = schema.Input.CallerResource;
        var declared = field ?? caller.SchemaFields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var isId = name.Equals("id", StringComparison.OrdinalIgnoreCase);
        var alternateKey = name.Equals("object_id", StringComparison.OrdinalIgnoreCase);
        // The direct store always sorts object_id and untyped id by its physical objectid column.
        if (schema.Binding is null && (alternateKey || (isId && declared is null)) &&
            caller.IsHiddenSchemaField(FieldNames.ObjectId))
        {
            return null;
        }

        if (declared is not null)
        {
            return SortableFieldName(declared);
        }

        if (schema.Binding is not { StorageType: MetadataV2StorageType.RelationalTable } binding)
        {
            return name;
        }

        return ResolveMappedAlias(name, caller, binding);
    }

    private static string? ResolveMappedAlias(string name, MetadataV2Object caller, MetadataV2StorageBinding binding)
    {
        var isId = name.Equals("id", StringComparison.OrdinalIgnoreCase);
        var alternateKey = name.Equals("object_id", StringComparison.OrdinalIgnoreCase);
        // Mapped tables have no implicit created_at or updated_at fields.
        if (!isId && !alternateKey && !name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (isId && caller.FindPrimaryIdField() is { } published)
        {
            return SortableFieldName(published);
        }

        return ResolveStorageKey(caller, binding, isId ? FieldNames.ObjectId : name);
    }

    private static string? ResolveStorageKey(
        MetadataV2Object resource, MetadataV2StorageBinding binding, string alias)
    {
        // A source table's published identifier can be a separate attribute from its storage key.
        var keyName = binding.ReadStringOption("primaryKeyColumn") ?? resource.FindPrimaryIdField()?.Name ?? FieldNames.ObjectId;
        var key = binding.FindDocumentStoreKeyField(resource) ?? resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(keyName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(field.SourceColumn, keyName, StringComparison.Ordinal));
        if (key is not null)
        {
            return SortableFieldName(key);
        }

        // A provider may supply an implicit object ID. Never let its alias select an unrelated source column.
        return resource.SchemaFields.Any(field => string.Equals(field.SourceColumn, alias, StringComparison.OrdinalIgnoreCase))
            ? null : alias;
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
}
