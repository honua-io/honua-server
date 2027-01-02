// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Geometries;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    // Stored queries are keyed by (serviceScope, queryId) so that queries created on one service
    // (tenant) are never visible or operable from another.
    private const string GlobalStoredQueryScope = "__global__";

    private static string ResolveStoredQueryScope(HttpContext context)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        return string.IsNullOrWhiteSpace(tenantId) ? GlobalStoredQueryScope : tenantId;
    }

    private static IWfsStoredQueryStore StoredQueryStore(HttpContext context)
        => context.RequestServices.GetRequiredService<IWfsStoredQueryStore>();

    private static WfsStoredQueryKey StoredQueryKey(HttpContext context, string id)
        => new(ResolveStoredQueryScope(context), id);

    private static async Task<StoredQueryDefinition[]> ListScopedStoredQueriesAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        var definitions = await StoredQueryStore(context)
            .ListAsync(ResolveStoredQueryScope(context), cancellationToken).ConfigureAwait(false);
        return definitions
            .Select(DeserializeStoredQueryDefinition)
            .OfType<StoredQueryDefinition>()
            .OrderBy(query => query.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<StoredQueryDefinition?> FindScopedStoredQueryAsync(
        HttpContext context, string id, CancellationToken cancellationToken)
    {
        var definition = await StoredQueryStore(context)
            .GetAsync(StoredQueryKey(context, id), cancellationToken).ConfigureAwait(false);
        return definition is null ? null : DeserializeStoredQueryDefinition(definition);
    }

    public async Task<IResult> HandleListStoredQueriesAsync(
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        // WFS ListStoredQueries is XML-only; don't 406 on `Accept: application/json`
        // default headers. The response is always application/xml.

        var descriptors = await WithoutRefusedTypesAsync(
            context,
            await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        var scopedQueries = await ListScopedStoredQueriesAsync(context, cancellationToken).ConfigureAwait(false);
        var xml = BuildListStoredQueriesXml(descriptors, scopedQueries);
        return Results.Content(xml, "application/xml", Encoding.UTF8);
    }


    public async Task<IResult> HandleDescribeStoredQueriesAsync(
        HttpContext context,
        string? storedQueryIds,
        CancellationToken cancellationToken = default)
    {
        var requestedIds = ParseQualifiedList(storedQueryIds);
        var (requestedDefinitions, invalidId) = requestedIds.Length == 0
            ? (await ListScopedStoredQueriesAsync(context, cancellationToken).ConfigureAwait(false), null)
            : await LoadRequestedStoredQueriesAsync(context, requestedIds, cancellationToken).ConfigureAwait(false);
        if (invalidId is not null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Stored query '{invalidId}' is not supported.",
                "storedquery_id");
        }

        var descriptors = await WithoutRefusedTypesAsync(
            context,
            await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        var includeBuiltIn = requestedIds.Length == 0 || requestedIds.Any(IsGetFeatureByIdStoredQuery);
        var xml = BuildDescribeStoredQueriesXml(descriptors, requestedDefinitions, includeBuiltIn);
        return Results.Content(xml, "application/xml", Encoding.UTF8);
    }

    private static async Task<(StoredQueryDefinition[] Definitions, string? InvalidId)> LoadRequestedStoredQueriesAsync(
        HttpContext context, string[] requestedIds, CancellationToken cancellationToken)
    {
        var found = new List<StoredQueryDefinition>(requestedIds.Length);
        foreach (var requestedId in requestedIds)
        {
            if (IsGetFeatureByIdStoredQuery(requestedId))
            {
                continue;
            }

            var definition = await FindScopedStoredQueryAsync(context, requestedId, cancellationToken).ConfigureAwait(false);
            if (definition is null)
            {
                return ([], requestedId);
            }

            found.Add(definition);
        }

        return (found.ToArray(), null);
    }


    internal static IResult? RequireStoredQueryEditor(HttpContext context)
    {
        var decision = ServiceDataEditorAuthorization.EvaluateGlobalDataEditor(context);
        if (decision.IsAllowed)
        {
            return null;
        }

        if (decision.RequiresAuthentication)
        {
            AccessPolicyHelpers.AppendAuthenticationChallenge(context);
            return Wfs20ErrorResults.CreateUnauthorized(
                context,
                "AccessDenied",
                AccessPolicyHelpers.AuthRequiredMessage);
        }

        return Wfs20ErrorResults.CreateForbidden(
            context,
            "AccessDenied",
            decision.FailureReason ?? "User does not have the required data editor role.");
    }

    public static async Task<IResult> HandleCreateStoredQueryAsync(
        HttpContext context, CancellationToken cancellationToken = default)
    {
        var editorError = RequireStoredQueryEditor(context);
        if (editorError is not null)
        {
            return editorError;
        }

        var document = GetParsedStoredQueryRequestDocument(context);
        if (document?.Root is null ||
            !string.Equals(document.Root.Name.LocalName, Wfs20Utilities.Operations.CreateStoredQuery, StringComparison.OrdinalIgnoreCase))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "OperationParsingFailed",
                "CreateStoredQuery requires a wfs:CreateStoredQuery XML request body.",
                "request");
        }

        var definitionElement = document.Root.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "StoredQueryDefinition", StringComparison.OrdinalIgnoreCase));
        if (definitionElement is null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "CreateStoredQuery requires a StoredQueryDefinition element.",
                "StoredQueryDefinition");
        }

        var id = definitionElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "id", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "StoredQueryDefinition requires an id attribute.",
                "id");
        }

        if (IsGetFeatureByIdStoredQuery(id))
        {
            return DuplicateStoredQueryResult(context, id);
        }

        var queryExpressionText = definitionElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "QueryExpressionText", StringComparison.OrdinalIgnoreCase));
        if (queryExpressionText is null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "StoredQueryDefinition requires a QueryExpressionText element.",
                "QueryExpressionText");
        }

        var language = queryExpressionText.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "language", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        if (!IsSupportedStoredQueryLanguage(language))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Unsupported stored query language '{language}'.",
                "language");
        }

        var query = queryExpressionText.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Query", StringComparison.OrdinalIgnoreCase));
        if (query is null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "QueryExpressionText requires a Query element.",
                "Query");
        }

        if (ValidateSupportedStoredQueryExpression(context, (document.Root, definitionElement, queryExpressionText)) is { } unsupportedError)
        {
            return unsupportedError;
        }

        var parameters = definitionElement.Elements()
            .Where(element => string.Equals(element.Name.LocalName, "Parameter", StringComparison.OrdinalIgnoreCase))
            .Select(element => new StoredQueryParameter(
                element.Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "name", StringComparison.OrdinalIgnoreCase))
                    ?.Value
                    .Trim() ?? string.Empty,
                element.Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "type", StringComparison.OrdinalIgnoreCase))
                    ?.Value
                    .Trim() ?? "xsd:string"))
            .Where(parameter => parameter.Name.Length > 0)
            .ToArray();
        var title = definitionElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Title", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        var abstractText = definitionElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Abstract", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        var returnFeatureTypes = queryExpressionText.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "returnFeatureTypes", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim() ?? string.Empty;
        var queryTypeNames = WfsTypeNameBinding.BindList(
            query.Attributes()
                .FirstOrDefault(attribute =>
                    string.Equals(attribute.Name.LocalName, "typeNames", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(attribute.Name.LocalName, "typeName", StringComparison.OrdinalIgnoreCase))
                ?.Value
                .Trim(),
            WfsTypeNameBinding.InScopeOf(query));
        var filterElement = query.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Filter", StringComparison.OrdinalIgnoreCase));
        var filterXml = filterElement is null ? null : XmlDocumentSerializer.Serialize(filterElement);

        var definition = new StoredQueryDefinition(
            id,
            title,
            abstractText,
            returnFeatureTypes,
            language!,
            queryTypeNames,
            filterXml,
            parameters);

        var serializedDefinition = SerializeStoredQueryDefinition(definition);
        if (ValidateStoredQueryDefinitionBounds(definition, serializedDefinition) is { } boundsError)
        {
            return Wfs20ErrorResults.CreateBadRequest(context, "InvalidParameterValue", boundsError, "StoredQueryDefinition");
        }

        var created = await StoredQueryStore(context).TryCreateAsync(
            new WfsStoredQueryEntry(StoredQueryKey(context, id), serializedDefinition),
            cancellationToken).ConfigureAwait(false);
        if (created == WfsStoredQueryCreateResult.DuplicateId)
        {
            return DuplicateStoredQueryResult(context, id);
        }

        if (created == WfsStoredQueryCreateResult.ScopeFull)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "OperationProcessingFailed",
                $"The maximum number of managed stored queries ({IWfsStoredQueryStore.MaxPerScope.ToString(CultureInfo.InvariantCulture)}) has been reached.",
                "storedquery_id");
        }

        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "CreateStoredQueryResponse", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("status", "OK");
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });
        return Results.Content(xml, "application/xml", Encoding.UTF8);
    }


    public static async Task<IResult> HandleDropStoredQueryAsync(
        HttpContext context,
        string? storedQueryId,
        CancellationToken cancellationToken = default)
    {
        var editorError = RequireStoredQueryEditor(context);
        if (editorError is not null)
        {
            return editorError;
        }

        if (string.IsNullOrWhiteSpace(storedQueryId))
        {
            storedQueryId = GetParsedStoredQueryRequestDocument(context)
                ?.Root
                ?.Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "id", StringComparison.OrdinalIgnoreCase))
                ?.Value
                .Trim();
        }

        if (string.IsNullOrWhiteSpace(storedQueryId))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "DropStoredQuery requires a stored query identifier.",
                "storedquery_id");
        }

        if (IsGetFeatureByIdStoredQuery(storedQueryId) ||
            !await StoredQueryStore(context)
                .DeleteAsync(StoredQueryKey(context, storedQueryId), cancellationToken).ConfigureAwait(false))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Stored query '{storedQueryId}' does not exist.",
                "storedquery_id");
        }

        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "DropStoredQueryResponse", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("status", "OK");
            writer.WriteEndElement();
            writer.WriteEndDocument();
        });
        return Results.Content(xml, "application/xml", Encoding.UTF8);
    }


    public async Task<IResult> HandleStoredQueryGetFeatureAsync(
        HttpContext context,
        string storedQueryId,
        string? featureId,
        string? typeNames,
        string? outputFormat,
        string? count,
        string? startIndex = null,
        string? sortBy = null,
        string? bbox = null,
        string? resourceId = null,
        string? propertyName = null,
        string? srsName = null,
        string? resultType = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsGetFeatureByIdStoredQuery(storedQueryId))
        {
            if (await FindScopedStoredQueryAsync(context, storedQueryId, cancellationToken).ConfigureAwait(false) is { } definition)
            {
                return await HandleManagedStoredQueryGetFeatureAsync(
                    context,
                    definition,
                    typeNames,
                    outputFormat,
                    count,
                    startIndex,
                    sortBy,
                    bbox,
                    resourceId,
                    propertyName,
                    srsName,
                    resultType,
                    cancellationToken).ConfigureAwait(false);
            }

            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Stored query '{storedQueryId}' is not supported.",
                "storedquery_id");
        }

        if (string.IsNullOrWhiteSpace(featureId))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Stored query 'GetFeatureById' requires an 'id' parameter.",
                "id");
        }

        var normalizedFormat = Wfs20Utilities.OutputFormats.NormalizeOutputFormat(outputFormat);
        if (!string.Equals(normalizedFormat, Wfs20Utilities.OutputFormats.Gml32, StringComparison.OrdinalIgnoreCase))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Stored query 'GetFeatureById' supports only '{Wfs20Utilities.OutputFormats.Gml32}'.",
                "outputFormat");
        }

        if (!Wfs20Utilities.TryParseCount(count, Wfs20Utilities.ResolveLimits(context), out _))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Invalid COUNT parameter '{count}'. COUNT must be a non-negative integer.",
                "count");
        }

        var descriptors = await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false);
        var descriptor = ResolveStoredQueryFeatureTypeDescriptor(descriptors, featureId);
        if (descriptor is null)
        {
            return CreateStoredQueryFeatureNotFoundResult(context, featureId);
        }

        descriptor = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];

        FeatureQuery query;
        try
        {
            var requestFilters = WfsCqlFilterHelper.ReadRequestFilters(context);
            var singleCql = WfsCqlFilterHelper.ResolveSingleTypeFilter(requestFilters.CqlFilter, null);
            query = await BuildStoredFeatureQueryAsync(
                descriptor, (featureId, requestFilters with { CqlFilter = singleCql }), cancellationToken).ConfigureAwait(false);
        }
        catch (WfsQueryException ex)
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            return Wfs20ErrorResults.CreateBadRequest(context, ex.ExceptionCode, ex.Message, ex.Locator);
        }

        var reader = await ResolveQueryReaderAsync(descriptor, cancellationToken).ConfigureAwait(false);
        var limitedQuery = query with { Limit = 1 };
        var plan = new LayerQueryPlan(descriptor, limitedQuery, 1, Reader: reader);
        var target = new StoredQueryFeatureTarget(context, featureId, plan);
        return NeedsStoredRowForETag(descriptor.Resource, limitedQuery)
            ? await ExecuteGetFeatureByIdWithETagAsync(target, cancellationToken).ConfigureAwait(false)
            : await ExecuteGetFeatureByIdGmlAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct StoredQueryFeatureTarget(HttpContext Context, string FeatureId, LayerQueryPlan Plan);

    private async Task<IResult> ExecuteGetFeatureByIdWithETagAsync(
        StoredQueryFeatureTarget target,
        CancellationToken cancellationToken)
    {
        var renderPlan = target.Plan with { WritesLinesAsCurves = ReaderFor(target.Plan) is IGmlFeatureStore };
        var sourceRows = await QuerySourceRowsAsync(renderPlan, renderPlan.GmlQuery, cancellationToken).ConfigureAwait(false);
        if (sourceRows.IsDefaultOrEmpty)
        {
            return CreateStoredQueryFeatureNotFoundResult(target.Context, target.FeatureId);
        }

        var row = sourceRows[0];
        TrySetSingleFeatureETag(
            target.Context,
            new SingleFeatureETagSource(renderPlan.Descriptor.Resource, renderPlan.Query, row));
        var xml = WriteXmlDocument(writer =>
        {
            var projection = new GmlProjection(renderPlan) { Standalone = true };
            var reader = new BoundedWkbReader();
            var geometry = projection.GeometryName is not null && row.Geometry is { Length: > 0 } bytes
                ? RingWindingNormalizer.NormalizeToRightHandRule(reader.Read(bytes))
                : null;
            writer.WriteStartDocument();
            WriteFeature(writer, projection, projection.CreateMember(GmlFeature.Create(row.Id, null, row.Attributes), geometry));
            writer.WriteEndDocument();
        });
        return Results.Content(xml, MediaTypes.Gml, Encoding.UTF8);
    }

    private async Task<IResult> ExecuteGetFeatureByIdGmlAsync(
        StoredQueryFeatureTarget target,
        CancellationToken cancellationToken)
    {
        var items = await QueryGmlFeaturesAsync(target.Plan, cancellationToken).ConfigureAwait(false);
        if (items.IsDefaultOrEmpty)
        {
            return CreateStoredQueryFeatureNotFoundResult(target.Context, target.FeatureId);
        }

        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            WriteFeature(writer, new GmlProjection(target.Plan) { Standalone = true }, items[0]);
            writer.WriteEndDocument();
        });
        return Results.Content(xml, MediaTypes.Gml, Encoding.UTF8);
    }


    private async ValueTask<FeatureQuery> BuildStoredFeatureQueryAsync(
        WfsFeatureTypeDescriptor descriptor,
        (string FeatureId, WfsRequestFilters Filters) input,
        CancellationToken cancellationToken)
    {
        return (await BuildFeatureQueryWithProjectionAsync(
            new WfsFeatureQueryRequest
            {
                Descriptor = descriptor,
                ResourceId = input.FeatureId,
                RequestFilters = input.Filters,
                ResourceIdMode = ResourceIdMatchingMode.SingleType
            },
            cancellationToken).ConfigureAwait(false)).Query;
    }

    private async Task<IResult> HandleManagedStoredQueryGetFeatureAsync(
        HttpContext context,
        StoredQueryDefinition definition,
        string? typeNames,
        string? outputFormat,
        string? count,
        string? startIndex,
        string? sortBy,
        string? bbox,
        string? resourceId,
        string? propertyName,
        string? srsName,
        string? resultType,
        CancellationToken cancellationToken)
    {
        var resolvedTypeNames = ResolveManagedStoredQueryTypeNames(definition, typeNames);
        if (string.IsNullOrWhiteSpace(resolvedTypeNames))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                $"Stored query '{definition.Id}' requires a typeName parameter.",
                "typeName");
        }

        var (resolvedFilter, filterError) = TryResolveManagedStoredQueryFilter(definition, context);
        if (filterError is not null)
        {
            return filterError;
        }
        if (RejectCqlOnFilteredStoredQuery(context, definition.Id, resolvedFilter) is { } cqlConflict)
        {
            return cqlConflict;
        }

        return await HandleGetFeatureAsync(
            context,
            resolvedTypeNames,
            outputFormat,
            count,
            startIndex: startIndex,
            sortBy: sortBy,
            bbox: bbox,
            filter: resolvedFilter,
            resourceId: resourceId,
            propertyName: propertyName,
            srsName: srsName,
            resultType: resultType,
            cancellationToken).ConfigureAwait(false);
    }

    // A stored query's own filter is FES; CQL_FILTER cannot be combined with it, and the generic
    // "FILTER and CQL_FILTER" message would name a FILTER the caller never sent.
    private static IResult? RejectCqlOnFilteredStoredQuery(HttpContext context, string storedQueryId, string? storedQueryFilter)
    {
        if (string.IsNullOrWhiteSpace(storedQueryFilter) ||
            string.IsNullOrWhiteSpace(WfsCqlFilterHelper.ReadRequestFilters(context).CqlFilter))
        {
            return null;
        }

        return Wfs20ErrorResults.CreateBadRequest(
            context,
            "InvalidParameterValue",
            $"Stored query '{storedQueryId}' defines its own filter, so CQL_FILTER cannot be added to it.",
            "cql_filter");
    }

    private static string? ResolveManagedStoredQueryTypeNames(StoredQueryDefinition definition, string? typeNames)
    {
        if (string.IsNullOrWhiteSpace(definition.QueryTypeNames))
        {
            return typeNames;
        }

        if (definition.QueryTypeNames.Contains("${typeName}", StringComparison.OrdinalIgnoreCase))
        {
            return typeNames;
        }

        return definition.QueryTypeNames;
    }


    private static (string? Filter, IResult? Error) TryResolveManagedStoredQueryFilter(
        StoredQueryDefinition definition, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(definition.FilterXml))
        {
            return (null, null);
        }

        var values = CollectStoredQueryParameterValues(definition, context);
        if (FindFirstMissingPlaceholderParameter(definition.FilterXml, definition.Parameters, values) is { } missing)
        {
            return (null, Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                $"Missing required stored query parameter '{missing}'.",
                missing));
        }

        if (values.Count == 0)
        {
            return (definition.FilterXml, null);
        }

        return TryReplacePlaceholdersSinglePass(definition.FilterXml, values) is { } expanded
            ? (expanded, null)
            : (null, Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Expanded stored query filter exceeds the maximum length of {MaxExpandedStoredQueryFilterLength} characters.",
                "filter"));
    }

    private static Dictionary<string, string> CollectStoredQueryParameterValues(
        StoredQueryDefinition definition, HttpContext context)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in definition.Parameters)
        {
            var value = context.Request.Query[parameter.Name].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(value) &&
                context.Items.TryGetValue(Wfs20DispatcherEndpoint.RequestParameterValuesItemKey, out var rawValues) &&
                rawValues is IReadOnlyDictionary<string, string> requestValues)
            {
                requestValues.TryGetValue(parameter.Name, out value);
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                values.TryAdd(parameter.Name, OutputText.EscapeXml(value));
            }
        }

        return values;
    }

    // Binds the feature type namespaces, so qualified feature type names written as content resolve.
    private static void WriteFeatureTypeNamespaces(XmlWriter writer, IEnumerable<WfsFeatureTypeDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors.DistinctBy(static descriptor => descriptor.NamespacePrefix))
        {
            writer.WriteAttributeString("xmlns", descriptor.NamespacePrefix, null, descriptor.NamespaceUri);
        }
    }

    private static string BuildListStoredQueriesXml(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        IReadOnlyList<StoredQueryDefinition> managedQueries)
    {
        return WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "ListStoredQueriesResponse", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            WriteFeatureTypeNamespaces(writer, descriptors);

            writer.WriteStartElement("wfs", "StoredQuery", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("id", GetFeatureByIdStoredQueryId);
            WriteStoredQueryTitle(writer, "Get feature by identifier");

            foreach (var descriptor in descriptors)
            {
                writer.WriteElementString("wfs", "ReturnFeatureType", Wfs20Utilities.WfsNamespace, descriptor.QualifiedName);
            }

            writer.WriteEndElement();

            foreach (var query in managedQueries)
            {
                writer.WriteStartElement("wfs", "StoredQuery", Wfs20Utilities.WfsNamespace);
                writer.WriteAttributeString("id", query.Id);
                WriteStoredQueryTitle(writer, query.Title ?? query.Id);
                foreach (var returnFeatureType in ParseReturnFeatureTypes(query.ReturnFeatureTypes, descriptors))
                {
                    writer.WriteElementString("wfs", "ReturnFeatureType", Wfs20Utilities.WfsNamespace, returnFeatureType);
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        });
    }


    private static string BuildDescribeStoredQueriesXml(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        IReadOnlyList<StoredQueryDefinition> managedQueries,
        bool includeBuiltIn)
    {
        return WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "DescribeStoredQueriesResponse", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "fes", null, Wfs20Utilities.FesNamespace);
            writer.WriteAttributeString("xmlns", "xsd", null, "http://www.w3.org/2001/XMLSchema");
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            WriteFeatureTypeNamespaces(writer, descriptors);

            if (includeBuiltIn)
            {
                writer.WriteStartElement("wfs", "StoredQueryDescription", Wfs20Utilities.WfsNamespace);
                writer.WriteAttributeString("id", GetFeatureByIdStoredQueryId);
                WriteStoredQueryTitle(writer, "Get feature by identifier");
                WriteStoredQueryAbstract(writer, "Returns a single feature that matches the supplied identifier.");
                writer.WriteStartElement("wfs", "Parameter", Wfs20Utilities.WfsNamespace);
                writer.WriteAttributeString("name", "id");
                writer.WriteAttributeString("type", "xsd:string");
                writer.WriteEndElement();

                foreach (var descriptor in descriptors)
                {
                    writer.WriteStartElement("wfs", "QueryExpressionText", Wfs20Utilities.WfsNamespace);
                    writer.WriteAttributeString("returnFeatureTypes", descriptor.QualifiedName);
                    writer.WriteAttributeString("language", WfsQueryExpressionLanguage);
                    writer.WriteAttributeString("isPrivate", XmlConvert.ToString(false));

                    writer.WriteStartElement("wfs", "Query", Wfs20Utilities.WfsNamespace);
                    writer.WriteAttributeString("typeNames", descriptor.QualifiedName);
                    writer.WriteStartElement("fes", "Filter", Wfs20Utilities.FesNamespace);
                    writer.WriteStartElement("fes", "ResourceId", Wfs20Utilities.FesNamespace);
                    writer.WriteAttributeString("rid", "${id}");
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            foreach (var query in managedQueries)
            {
                writer.WriteStartElement("wfs", "StoredQueryDescription", Wfs20Utilities.WfsNamespace);
                writer.WriteAttributeString("id", query.Id);
                WriteStoredQueryTitle(writer, query.Title ?? query.Id);
                if (!string.IsNullOrWhiteSpace(query.Abstract))
                {
                    WriteStoredQueryAbstract(writer, query.Abstract);
                }

                foreach (var parameter in query.Parameters)
                {
                    writer.WriteStartElement("wfs", "Parameter", Wfs20Utilities.WfsNamespace);
                    writer.WriteAttributeString("name", parameter.Name);
                    writer.WriteAttributeString("type", parameter.Type);
                    writer.WriteEndElement();
                }

                writer.WriteStartElement("wfs", "QueryExpressionText", Wfs20Utilities.WfsNamespace);
                writer.WriteAttributeString("returnFeatureTypes", query.ReturnFeatureTypes);
                writer.WriteAttributeString("language", query.Language);
                writer.WriteAttributeString("isPrivate", XmlConvert.ToString(false));
                writer.WriteStartElement("wfs", "Query", Wfs20Utilities.WfsNamespace);
                if (!string.IsNullOrWhiteSpace(query.QueryTypeNames))
                {
                    writer.WriteAttributeString("typeNames", query.QueryTypeNames);
                }

                if (!string.IsNullOrWhiteSpace(query.FilterXml))
                {
                    WriteRawXmlFragment(writer, query.FilterXml);
                }

                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        });
    }


    private static void WriteStoredQueryTitle(XmlWriter writer, string value)
    {
        writer.WriteStartElement("wfs", "Title", Wfs20Utilities.WfsNamespace);
        writer.WriteAttributeString("xml", "lang", "http://www.w3.org/XML/1998/namespace", "en");
        writer.WriteString(value);
        writer.WriteEndElement();
    }


    private static void WriteStoredQueryAbstract(XmlWriter writer, string value)
    {
        writer.WriteStartElement("wfs", "Abstract", Wfs20Utilities.WfsNamespace);
        writer.WriteAttributeString("xml", "lang", "http://www.w3.org/XML/1998/namespace", "en");
        writer.WriteString(value);
        writer.WriteEndElement();
    }


    private static IResult DuplicateStoredQueryResult(HttpContext context, string id)
        => Wfs20ErrorResults.CreateBadRequest(
            context,
            "DuplicateStoredQueryIdValue",
            $"Stored query '{id}' already exists.",
            id);


    private static bool IsGetFeatureByIdStoredQuery(string storedQueryId)
        => string.Equals(storedQueryId, GetFeatureByIdStoredQueryId, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(storedQueryId, GetFeatureByIdStoredQueryUri, StringComparison.OrdinalIgnoreCase);


    private static bool IsSupportedStoredQueryLanguage(string? language)
        => string.Equals(language, WfsQueryExpressionLanguage, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(language, LegacyWfsQueryExpressionLanguage, StringComparison.OrdinalIgnoreCase);


    private static XDocument? GetParsedStoredQueryRequestDocument(HttpContext context)
        => context.Items.TryGetValue(Wfs20DispatcherEndpoint.ParsedXmlDocumentItemKey, out var value) &&
           value is XDocument document
            ? document
            : null;


    private static string[] ParseReturnFeatureTypes(
        string returnFeatureTypes,
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors)
    {
        var values = returnFeatureTypes.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length > 0)
        {
            return values;
        }

        return descriptors.Select(descriptor => descriptor.QualifiedName).ToArray();
    }


    private static void WriteRawXmlFragment(XmlWriter writer, string xml)
    {
        using var reader = XmlReader.Create(
            new StringReader(xml),
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
        writer.WriteNode(reader, false);
    }

    private static WfsFeatureTypeDescriptor? ResolveStoredQueryFeatureTypeDescriptor(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        string featureId)
    {
        var trimmedFeatureId = featureId.Trim();
        if (trimmedFeatureId.Contains('.', StringComparison.Ordinal))
        {
            return FindFeatureIdOwner(descriptors, trimmedFeatureId);
        }

        return descriptors.Count == 1
            ? descriptors[0]
            : null;
    }

    internal static string SerializeStoredQueryDefinition(StoredQueryDefinition definition)
        => JsonSerializer.Serialize(definition, WfsStoredQueryJsonContext.Default.StoredQueryDefinition);

    internal static StoredQueryDefinition? DeserializeStoredQueryDefinition(string json)
        => JsonSerializer.Deserialize(json, WfsStoredQueryJsonContext.Default.StoredQueryDefinition);

    internal sealed record StoredQueryDefinition(
        string Id,
        string? Title,
        string? Abstract,
        string ReturnFeatureTypes,
        string Language,
        string? QueryTypeNames,
        string? FilterXml,
        IReadOnlyList<StoredQueryParameter> Parameters);

    internal sealed record StoredQueryParameter(string Name, string Type);

}

// Stored definitions keep PascalCase property names.
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(Wfs20Handler.StoredQueryDefinition))]
[JsonSerializable(typeof(Wfs20Handler.StoredQueryParameter))]
[JsonSerializable(typeof(IReadOnlyList<Wfs20Handler.StoredQueryParameter>))]
internal sealed partial class WfsStoredQueryJsonContext : JsonSerializerContext;
