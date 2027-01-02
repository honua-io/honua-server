// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed class AttachmentOperations
{
}

internal static partial class AttachmentEndpoints
{
    private static readonly ISet<string> SupportedAttachmentContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "application/x-www-form-urlencoded",
        "multipart/form-data"
    };

    // Mutation routes are AllowAnonymous so the per-layer access check can run; every handler calls RequireResourceAccess before storage, and dropping AllowAnonymous without moving that gate into the pipeline locks out callers whose permissions live on the layer.
    public static IEndpointRouteBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Query attachments for a feature
        endpoints.Map("/rest/services/{serviceId}/FeatureServer/{layerId:int}/queryAttachments", HandleQueryAttachments)
            .WithDisplayName("Query Feature Attachments")
            .WithName("QueryAttachments")
            .WithSummary("Query attachments for a feature")
            .WithDescription("Returns all attachments for a specific feature")
            .WithTags("FeatureServer", "Attachments")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            // queryAttachments reflects mutable per-feature attachment state; the anonymous-only
            // output-cache base policy is not evicted on attachment edits, so a cached empty
            // result would shadow a freshly added attachment for the same objectIds. Opt out so
            // GET queryAttachments stays consistent with addAttachment.
            .CacheOutput(policy => policy.NoCache());

        endpoints.Map("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/attachments", HandleAttachmentInfos)
            .WithDisplayName("Get Feature Attachment Infos")
            .WithName("AttachmentInfos")
            .WithSummary("Get attachment infos for a specific feature")
            .WithDescription("Returns the canonical attachment infos resource for a feature")
            .WithTags("FeatureServer", "Attachments")
            // GET and POST both, like queryAttachments above. The GSR REST contract is that a
            // resource answers either verb, and desktop GSR clients list a feature's attachments with
            // POST: a GET-only mapping answered that POST with a 405 envelope, which they read as
            // a successful response carrying no attachmentInfos and reported "Attachments (0)"
            // even straight after their own successful addAttachment.
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            // Per-feature attachment lists are mutable: an addAttachment/updateAttachment/
            // deleteAttachments must be visible to the very next get_list for the same OID.
            // The anonymous-only output-cache base policy would otherwise cache the empty
            // list returned before an add (the layer tag is not evicted on attachment edits),
            // so the GSR SDK add(oid) -> get_list(oid) -> download(oid,id) round-trip
            // returns a stale []. Opt this read out of output caching.
            .CacheOutput(policy => policy.NoCache());

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/addAttachment", HandleAddAttachment)
            .WithDisplayName("Add Feature Attachment")
            .WithName("AddAttachment")
            .WithSummary("Add an attachment to a feature")
            .WithDescription("Upload a file attachment to a specific feature")
            .WithTags("FeatureServer", "Attachments")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .AllowAnonymous()
            .DisableAntiforgery();

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/updateAttachment", HandleUpdateAttachment)
            .WithDisplayName("Update Feature Attachment")
            .WithName("UpdateAttachment")
            .WithSummary("Update an attachment's metadata")
            .WithDescription("Update keywords and other metadata for an existing attachment")
            .WithTags("FeatureServer", "Attachments")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .AllowAnonymous();

        endpoints.MapPost("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/deleteAttachments", HandleDeleteAttachments)
            .WithDisplayName("Delete Feature Attachments")
            .WithName("DeleteAttachments")
            .WithSummary("Delete attachments from a feature")
            .WithDescription("Delete one or more attachments from a specific feature")
            .WithTags("FeatureServer", "Attachments")
            .AllowAnonymous();

        // Download attachment content
        endpoints.Map("/rest/services/{serviceId}/FeatureServer/{layerId:int}/{featureId:long}/attachments/{attachmentId:long}", HandleDownloadAttachment)
            .WithDisplayName("Download Feature Attachment")
            .WithName("DownloadAttachment")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            // Clients reading file downloads trust the HTTP status; do not return error text as 200.
            .WithMetadata(GeoServicesErrorHttpStatusMetadata.Instance)
            .WithSummary("Download attachment content")
            .WithDescription("Download the binary content of a specific attachment")
            .WithTags("FeatureServer", "Attachments")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            // Attachment content is mutable (updateAttachment replaces bytes) and addressed by
            // a freshly minted attachmentId; the anonymous-only output-cache base policy would
            // otherwise cache a download (or a 404 produced before the row existed) under the
            // stable per-attachment URL. Opt downloads out so the SDK download(oid, id) call
            // returns the bytes that were just added/replaced.
            .CacheOutput(policy => policy.NoCache());

        return endpoints;
    }

    private static Task HandleQueryAttachments(HttpContext context)
        => HandleQueryAttachmentsCoreAsync(context, "FeatureServer");

    private static async Task HandleQueryAttachmentsCoreAsync(HttpContext context, string requiredProtocol)
    {
        var resource = await TryValidateLayerAccessAsync(
            context,
            new AttachmentLayerAccessRequest(RequiredProtocol: requiredProtocol));
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var cancellationToken = context.RequestAborted;

        Dictionary<string, StringValues> values;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await FeatureServerEndpoints.TryReadRequestValuesAsync(context.Request, cancellationToken);
            var queryValues = FeatureServerEndpoints.ToCaseInsensitiveDictionary(context.Request.Query);

            if (bodyValues == null)
            {
                if (FeatureServerEndpoints.TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    await FeatureServerEndpoints.CreateUnsupportedRequestContentTypeResult(context, receivedContentType).ExecuteAsync(context);
                    return;
                }

                if (!string.Equals(readError, "Request body is required.", StringComparison.OrdinalIgnoreCase))
                {
                    await RouteValidationHelpers.WriteValidationErrorAsync(context, readError ?? "Invalid request body.");
                    return;
                }

                values = queryValues;
            }
            else
            {
                foreach (var pair in bodyValues)
                {
                    queryValues[pair.Key] = pair.Value;
                }

                values = queryValues;
            }
        }
        else
        {
            values = FeatureServerEndpoints.ToCaseInsensitiveDictionary(context.Request.Query);
        }

        // globalIds is a documented GSR parameter, but Honua attachments are keyed by
        // integer object IDs only (no global/GUID identity column), so we cannot resolve
        // it. Reject explicitly rather than silently ignore so clients do not assume a
        // global-id filter was applied.
        if (values.ContainsKey("globalIds") || values.ContainsKey("globalids"))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                "globalIds is not supported; query attachments by objectIds.");
            return;
        }

        if (!TryParseObjectIds(values, out var featureIds, out var objectIdsError))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, objectIdsError ?? "objectIds parameter is required");
            return;
        }

        // Cap objectIds to MaxRecordCount to prevent an unbounded N+1 query fan-out
        // (one attachmentStore.ListAsync per id). Mirrors the ResolveMaxRelatedRecordsObjectIdCount
        // cap used on queryRelatedRecords.
        var queryLimits = EffectiveLimits.For(context.RequestServices).Query;
        var maxObjectIdCount = Math.Max(1, queryLimits.MaxRecordCount);
        if (featureIds.Length > maxObjectIdCount)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                $"objectIds may contain at most {maxObjectIdCount} values; {featureIds.Length} were supplied.");
            return;
        }

        if (!TryParseReturnUrl(values, out var returnUrl, out var returnUrlError))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, returnUrlError ?? "returnUrl must be a boolean value");
            return;
        }

        if (!TryParseAttachmentFilter(values, out var filter, out var filterError))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, filterError ?? "Invalid attachment filter parameter");
            return;
        }

        // definitionExpression narrows the parent feature set with a SQL WHERE clause.
        // Resolve it through the shared filter-expression pipeline so the SQL is safely
        // parameterised and schema-validated before being sent to the feature reader.
        var definitionExpression = GetFirst(values, "definitionExpression", "definitionexpression");
        SqlFragment? definitionSqlFilter = null;
        if (!string.IsNullOrWhiteSpace(definitionExpression))
        {
            var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
            // The caller's view of the layer: a masked field reads as an undeclared one, and a refused layer is refused.
            var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, resource.Value.Resource, cancellationToken).ConfigureAwait(false);
            var translation = GeoServicesWhereClause.Translate(filterService, callerResource, definitionExpression);
            if (!translation.IsSuccess)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(
                    context,
                    "definitionExpression is not a valid WHERE clause for this layer.");
                return;
            }

            definitionSqlFilter = translation.SqlFilter;
        }

        // Apply published-source visibility even when no definitionExpression was
        // supplied. Attachment metadata must not reveal a deleted or hidden parent
        // merely because a stale row remains in the default feature-store snapshot.
        // Custom object-id layers publish a different id than the storage row, so
        // visibility and the attachment store both use the resolved storage id.
        var objectIdFilterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        IReadOnlyDictionary<long, long> storageIdsByPublic;
        try
        {
            storageIdsByPublic = await GeoServicesFeatureObjectIdResolver.ResolveStorageIdsAsync(
                resource.Value.Reader,
                objectIdFilterService,
                resource.Value.Resource,
                layerId,
                featureIds,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, ex.Message);
            return;
        }

        var visibleStorageIds = await FilterVisibleAttachmentParentsAsync(
            resource.Value.Reader,
            layerId,
            storageIdsByPublic.Values.Distinct().ToArray(),
            new AttachmentParentFilter(definitionExpression, definitionSqlFilter),
            cancellationToken).ConfigureAwait(false);
        var visibleByPublic = VisibleAttachmentStorageIds(featureIds, storageIdsByPublic, visibleStorageIds);

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.QueryAttachmentsAsync(
            layerId,
            visibleByPublic.Keys.ToArray(),
            returnUrl,
            filter,
            attachmentStore,
            logger,
            context,
            cancellationToken,
            visibleByPublic,
            resource.Value.Publication.LayerIndex);

        await result.ExecuteAsync(context);
    }

    // Handlers delegate directly to AttachmentHandler methods for implementation.
}
