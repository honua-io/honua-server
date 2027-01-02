// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed class StoredQueryGetPropertyValueRequest
{
    public required string StoredQueryId { get; init; }
    public string? FeatureId { get; init; }
    public string? TypeNames { get; init; }
    public string? ValueReference { get; init; }
    public bool ValueReferenceSpecified { get; init; }
    public string? OutputFormat { get; init; }
    public string? Count { get; init; }
    public string? StartIndex { get; init; }
    public string? Bbox { get; init; }
    public string? ResourceId { get; init; }
    public string? SrsName { get; init; }
    public string? SortBy { get; init; }
    public string? ResultType { get; init; }
}

internal sealed partial class Wfs20Handler
{
    public async Task<IResult> HandleStoredQueryGetPropertyValueAsync(
        HttpContext context,
        StoredQueryGetPropertyValueRequest request,
        CancellationToken cancellationToken = default)
    {
        if (ValidateGetPropertyValueReference(context, (request.ValueReference, request.ValueReferenceSpecified)) is { } error)
        {
            return error;
        }

        if (!IsGetFeatureByIdStoredQuery(request.StoredQueryId))
        {
            return await HandleManagedStoredQueryGetPropertyValueAsync(context, request, cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(request.FeatureId))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context, "MissingParameterValue", "Stored query 'GetFeatureById' requires an 'id' parameter.", "id");
        }

        var descriptors = await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false);
        var descriptor = ResolveStoredQueryFeatureTypeDescriptor(descriptors, request.FeatureId);
        if (descriptor is null)
        {
            return CreateStoredQueryFeatureNotFoundResult(context, request.FeatureId);
        }

        return await ExecuteStoredQueryGetPropertyValueAsync(
            context, (descriptor.QualifiedName, null, request.FeatureId, request.Count ?? "1", request), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IResult> HandleManagedStoredQueryGetPropertyValueAsync(
        HttpContext context,
        StoredQueryGetPropertyValueRequest request,
        CancellationToken cancellationToken)
    {
        var definition = await FindScopedStoredQueryAsync(context, request.StoredQueryId, cancellationToken)
            .ConfigureAwait(false);
        if (definition is null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context, "InvalidParameterValue", $"Stored query '{request.StoredQueryId}' is not supported.", "storedquery_id");
        }

        var resolvedTypeNames = ResolveManagedStoredQueryTypeNames(definition, request.TypeNames);
        if (string.IsNullOrWhiteSpace(resolvedTypeNames))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context, "MissingParameterValue", $"Stored query '{definition.Id}' requires a typeName parameter.", "typeName");
        }

        var (resolvedFilter, filterError) = TryResolveManagedStoredQueryFilter(definition, context);
        if (filterError is not null)
        {
            return Wfs20ErrorResults.CreateBadRequest(context, "InvalidParameterValue", filterError, "filter");
        }
        if (RejectCqlOnFilteredStoredQuery(context, definition.Id, resolvedFilter) is { } cqlConflict)
        {
            return cqlConflict;
        }

        return await ExecuteStoredQueryGetPropertyValueAsync(
            context, (resolvedTypeNames, resolvedFilter, request.ResourceId, request.Count, request), cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<IResult> ExecuteStoredQueryGetPropertyValueAsync(
        HttpContext context,
        (string TypeNames, string? Filter, string? ResourceId, string? Count, StoredQueryGetPropertyValueRequest Request) resolved,
        CancellationToken cancellationToken)
        => HandleGetPropertyValueAsync(
            context,
            resolved.TypeNames,
            resolved.Request.ValueReference,
            resolved.Request.ValueReferenceSpecified,
            resolved.Request.OutputFormat,
            resolved.Count,
            resolved.Request.StartIndex,
            resolved.Request.Bbox,
            resolved.Filter,
            resolved.ResourceId,
            resolved.Request.SrsName,
            resolved.Request.SortBy,
            resolved.Request.ResultType,
            cancellationToken);

    private static IResult? ValidateGetPropertyValueReference(
        HttpContext context,
        (string? Value, bool Specified) valueReference)
    {
        if (!valueReference.Specified)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context, "MissingParameterValue", "Missing required 'valueReference' parameter for GetPropertyValue.", "valueReference");
        }

        return string.IsNullOrWhiteSpace(valueReference.Value)
            ? Wfs20ErrorResults.CreateBadRequest(
                context, "InvalidParameterValue", "The 'valueReference' parameter must not be empty for GetPropertyValue.", "valueReference")
            : null;
    }
}
