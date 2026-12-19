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

    public string? Filter { get; init; }

    public int? Limit { get; init; }

    public int? Offset { get; init; }

    public string? Bbox { get; init; }

    public string? Datetime { get; init; }

    public string? Ids { get; init; }

    public string? Properties { get; init; }

    public string? Sortby { get; init; }

    public string? Crs { get; init; }

    public string? F { get; init; }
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
    }

    public OgcFeaturesQueryParameters Parameters { get; }
    public MetadataV2Object Resource { get; }
    public MetadataV2Object CallerResource { get; }

    public static OgcFeaturesQueryInput FromRegisteredQuery(
        OgcFeaturesQueryParameters parameters, FeatureProviderQueryRouter.RegisteredQuery query)
        => new(parameters, query.Resource, query.CallerResource);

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
            var visibleResource = callerResource with
            {
                SchemaFields = callerResource.SchemaFields.Where(field => !field.Hidden).ToArray()
            };
            var filterResult = await _filterProcessor.ProcessFiltersAsync(
                parameters.Request,
                visibleResource,
                parameters.Filter,
                parameters.Bbox,
                parameters.Datetime,
                parameters.Crs,
                cancellationToken);
            if (!filterResult.IsSuccess)
            {
                return QueryAdapterResult.Failure(filterResult.ErrorMessage ?? "Invalid query parameters.");
            }

            var maxOffset = _queryValidator.QueryLimits.MaxOffset;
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

            if (!TryParseProperties(parameters.Properties, visibleResource, out var selectedProperties, out var propertiesError))
            {
                return QueryAdapterResult.Failure(propertiesError ?? "Invalid properties parameter.");
            }

            var sortSchema = new SortSchema(callerResource, visibleResource, sortBinding);
            if (!TryParseSortBy(parameters.Sortby, sortSchema, out var orderBy, out var sortByError))
            {
                return QueryAdapterResult.Failure(sortByError ?? "Invalid sortby parameter.");
            }

            QueryFilter? queryFilter = null;
            var sqlFilter = SqlFragmentHelpers.CombineSqlFilters(filterResult.SqlFilter, idsSqlFilter);
            if (sqlFilter != null)
            {
                queryFilter = QueryFilter.FromSql(sqlFilter);
            }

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

    private static bool TryParseProperties(
        string? rawProperties,
        MetadataV2Object resource,
        out ImmutableArray<string>? properties,
        out string? error)
    {
        properties = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawProperties) ||
            string.Equals(rawProperties.Trim(), "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (HasEmptyCommaSeparatedToken(rawProperties))
        {
            error = "Parameter 'properties' contains an empty field name.";
            return false;
        }

        var tokens = rawProperties.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            error = "Parameter 'properties' must contain at least one field name.";
            return false;
        }

        var fieldsByName = resource.SchemaFields
            .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var selected = ImmutableArray.CreateBuilder<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in tokens)
        {
            if (!IsSimpleFieldName(token))
            {
                error = $"Invalid properties field '{token}'.";
                return false;
            }

            if (!fieldsByName.TryGetValue(token, out var field))
            {
                error = $"Unknown properties field '{token}'.";
                return false;
            }

            if (seen.Add(field.Name))
            {
                selected.Add(field.Name);
            }
        }

        properties = selected.ToImmutable();
        return true;
    }

    private readonly record struct SortSchema(
        MetadataV2Object Caller, MetadataV2Object Visible, MetadataV2StorageBinding? Binding);

    private static bool TryParseSortBy(
        string? rawSortBy,
        SortSchema schema,
        out ImmutableArray<OrderByClause>? orderBy,
        out string? error)
    {
        orderBy = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawSortBy))
        {
            return true;
        }

        if (HasEmptyCommaSeparatedToken(rawSortBy))
        {
            error = "Parameter 'sortby' contains an empty field expression.";
            return false;
        }

        var tokens = rawSortBy.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            error = "Parameter 'sortby' must contain at least one field expression.";
            return false;
        }

        var normalized = new List<string>(tokens.Length);
        for (var tokenIndex = 0; tokenIndex < tokens.Length; tokenIndex++)
        {
            var token = tokens[tokenIndex].Trim();
            if (token.Length == 0)
            {
                error = "Invalid sortby expression.";
                return false;
            }

            var ascending = true;
            if (token[0] is '+' or '-')
            {
                ascending = token[0] != '-';
                token = token[1..].Trim();
            }

            if (token.Length == 0)
            {
                error = "Invalid sortby expression.";
                return false;
            }

            if (!IsSimpleFieldName(token))
            {
                error = $"Invalid sortby field '{token}'.";
                return false;
            }

            var field = ResolveSortName(token, schema);
            if (field is null || !IsSimpleFieldName(field))
            {
                error = $"Unknown sortby value: {token}";
                return false;
            }

            normalized.Add(ascending ? field : $@"{field} DESC");
        }

        try
        {
            orderBy = OrderByParsing.ParseFeatureServerOrderBy(
                string.Join(",", normalized),
                schema.Visible,
                SortByCoreFields);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message.Replace("orderByFields", "sortby", StringComparison.OrdinalIgnoreCase);
            return false;
        }
    }

    private static string? ResolveSortName(string name, SortSchema schema)
    {
        if (!SortByCoreFields.Contains(name))
        {
            return name;
        }

        // An explicit field owns its spelling, even when hidden. Never reinterpret it as an alias.
        var fields = schema.Caller.SchemaFields;
        var declared = fields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var isId = name.Equals("id", StringComparison.OrdinalIgnoreCase);
        var alternateKey = name.Equals("object_id", StringComparison.OrdinalIgnoreCase);
        // The direct store always sorts object_id and untyped id by its physical objectid column.
        if (schema.Binding is null && (alternateKey || (isId && declared is null)) &&
            schema.Caller.IsHiddenSchemaField(FieldNames.ObjectId))
        {
            return null;
        }

        if (declared is not null)
        {
            return declared.Hidden ? null : declared.Name;
        }

        if (schema.Binding is not { StorageType: MetadataV2StorageType.RelationalTable } binding)
        {
            return name;
        }

        return ResolveMappedAlias(name, schema.Caller, binding);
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
            return published.Hidden ? null : published.Name;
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
            return key.Hidden ? null : key.Name;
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

    private static bool HasEmptyCommaSeparatedToken(string value)
        => value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
}
