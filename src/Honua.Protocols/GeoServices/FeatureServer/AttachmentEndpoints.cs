// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

    private static async Task HandleQueryAttachments(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context);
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
        if (!string.IsNullOrWhiteSpace(definitionExpression))
        {
            var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
            // The caller's view of the layer: a masked field reads as an undeclared one, and a refused layer is refused.
            var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, resource.Value.Resource, cancellationToken).ConfigureAwait(false);
            if (!GeoServicesWhereClause.Translate(filterService, callerResource, definitionExpression).IsSuccess)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(
                    context,
                    "definitionExpression is not a valid WHERE clause for this layer.");
                return;
            }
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
            definitionExpression,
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

    [RequiresPublishedLayerScope]
    internal static async Task<long[]> FilterVisibleAttachmentParentsAsync(
        IFeatureReader reader,
        int layerId,
        long[] featureIds,
        string? validatedDefinitionExpression,
        CancellationToken cancellationToken)
    {
        // Stay below Oracle's 1000-item IN limit, SQL Server's 2100 total parameters,
        // and the federated GSR reader's 2000-ID limit, with room for filter values.
        const int parentBatchSize = 500;
        var allowed = new HashSet<long>();
        var queries = featureIds.Chunk(parentBatchSize).Select(batch => new FeatureQuery
        {
            ObjectIds = ImmutableArray.CreateRange(batch),
            // Each provider translates the already validated canonical WHERE itself.
            Where = string.IsNullOrWhiteSpace(validatedDefinitionExpression) ? null : validatedDefinitionExpression,
            ExcludeAttributes = true
        });
        foreach (var query in queries)
        {
            var matches = await reader.QueryObjectIdsAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            allowed.UnionWith(matches);
        }

        return Array.FindAll(featureIds, allowed.Contains);
    }

    internal static Dictionary<long, long> VisibleAttachmentStorageIds(
        IReadOnlyList<long> publicObjectIds,
        IReadOnlyDictionary<long, long> storageIdByPublicObjectId,
        IReadOnlyCollection<long> visibleStorageIds)
    {
        var visible = visibleStorageIds as ISet<long> ?? visibleStorageIds.ToHashSet();
        var result = new Dictionary<long, long>(publicObjectIds.Count);
        foreach (var publicObjectId in publicObjectIds)
        {
            if (storageIdByPublicObjectId.TryGetValue(publicObjectId, out var storageId) &&
                visible.Contains(storageId))
            {
                result[publicObjectId] = storageId;
            }
        }

        return result;
    }

    private static async Task HandleAddAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Insert);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var form = await TryReadAttachmentFormAsync(context);
        // codeql[cs/user-controlled-bypass]: a missing form fails closed (the reader
        // already wrote the media-type error). Layer write authorization is
        // TryValidateLayerAccessAsync above, which returns before this check. Supplying
        // a form cannot skip that decision or the owner-edit check below.
        if (form == null)
        {
            return;
        }

        var objectIdValue = context.Request.Query.TryGetValue("objectId", out var queryObjectId)
            ? queryObjectId.ToString()
            : null;

        if (string.IsNullOrWhiteSpace(objectIdValue) &&
            form.TryGetValue("objectId", out var formObjectId))
        {
            objectIdValue = formObjectId.ToString();
        }

        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (form.Files.Count == 0)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "At least one file must be uploaded");
            return;
        }

        var file = form.Files[0];
        var keywords = form.TryGetValue("keywords", out var keywordsValue) ? keywordsValue.ToString() : null;

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Update,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await ExecuteAddAttachmentAsync(
            new AddAttachmentCall(
                context, layerId, featureId, file, keywords,
                attachmentStore, limitsOptions.Value.Attachments, securityOptions.Value, logger, feature.Value.Id),
            context.RequestAborted).ConfigureAwait(false);

        if (result is not null)
        {
            await result.ExecuteAsync(context);
        }
    }

    private static async Task<IResult?> ExecuteAddAttachmentAsync(
        AddAttachmentCall call,
        CancellationToken cancellationToken)
    {
        if (!HttpWriteIdempotency.HasHeader(call.Context))
        {
            return await AttachmentHandler.AddAttachmentAsync(
                call.Context, call.LayerId, call.FeatureId, call.File, call.Keywords,
                call.AttachmentStore, call.Limits, call.SecurityOptions, call.Logger,
                cancellationToken, call.StorageFeatureId).ConfigureAwait(false);
        }

        var metadata = HttpWriteIdempotency.BuildUploadMetadata(call.LayerId, call.FeatureId, call.File, call.Keywords);
        var write = new HttpIdempotentWrite(
            $"gsr:attachments:add:{call.LayerId.ToString(CultureInfo.InvariantCulture)}:{call.FeatureId.ToString(CultureInfo.InvariantCulture)}",
            ct => HttpWriteIdempotency.HashUploadAsync(metadata, call.File, ct),
            async ct =>
            {
                var result = await AttachmentHandler.AddAttachmentAsync(
                    call.Context, call.LayerId, call.FeatureId, call.File, call.Keywords,
                    call.AttachmentStore, call.Limits, call.SecurityOptions, call.Logger,
                    ct, call.StorageFeatureId).ConfigureAwait(false);
                await result.ExecuteAsync(call.Context).ConfigureAwait(false);
            });
        await HttpWriteIdempotency.RunAsync(call.Context, write, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private sealed record AddAttachmentCall(
        HttpContext Context,
        int LayerId,
        long FeatureId,
        IFormFile File,
        string? Keywords,
        IAttachmentStore AttachmentStore,
        AttachmentLimits Limits,
        FileUploadSecurityOptions SecurityOptions,
        ILogger<AttachmentOperations> Logger,
        long? StorageFeatureId);

    private static async Task HandleUpdateAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Update);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var form = await TryReadAttachmentFormAsync(context);
        // codeql[cs/user-controlled-bypass]: a missing form fails closed (the reader
        // already wrote the media-type error). Layer write authorization is
        // TryValidateLayerAccessAsync above, which returns before this check. Supplying
        // a form cannot skip that decision or the owner-edit check below.
        if (form == null)
        {
            return;
        }

        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        var objectIdValue = form.TryGetValue("objectId", out var formObjectId)
            ? formObjectId.ToString()
            : context.Request.Query.TryGetValue("objectId", out var queryObjectId)
                ? queryObjectId.ToString()
                : null;

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Update,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentIdRaw = form.TryGetValue("attachmentId", out var attachmentIdValue)
            ? attachmentIdValue.ToString()
            : context.Request.Query.TryGetValue("attachmentId", out var queryAttachmentId)
                ? queryAttachmentId.ToString()
                : null;

        if (!long.TryParse(attachmentIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attachmentId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentId parameter is required");
            return;
        }

        var keywords = form.TryGetValue("keywords", out var keywordsValue) ? keywordsValue.ToString() : null;
        var file = form.Files.Count > 0 ? form.Files[0] : null;

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var securityOptions = context.RequestServices.GetRequiredService<IOptions<FileUploadSecurityOptions>>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.UpdateAttachmentAsync(
            context,
            layerId,
            featureId,
            attachmentId,
            file,
            keywords,
            attachmentStore,
            limitsOptions.Value.Attachments,
            securityOptions.Value,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    private static async Task HandleDeleteAttachments(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context, AccessScope.Write, AuthorizationOperation.Delete);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;
        var routeFeatureId = TryGetRouteLongValue(context, "featureId", out var routeFeatureIdError);
        if (routeFeatureIdError != null)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, routeFeatureIdError);
            return;
        }

        var form = await TryReadAttachmentFormAsync(context);
        // codeql[cs/user-controlled-bypass]: a missing form fails closed (the reader
        // already wrote the media-type error). Layer write authorization is
        // TryValidateLayerAccessAsync above, which returns before this check. Supplying
        // a form cannot skip that decision or the owner-edit check below.
        if (form == null)
        {
            return;
        }

        var objectIdValue = form.TryGetValue("objectId", out var formObjectId)
            ? formObjectId.ToString()
            : context.Request.Query.TryGetValue("objectId", out var queryObjectId)
                ? queryObjectId.ToString()
                : null;

        long featureId;
        if (routeFeatureId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(objectIdValue) &&
                long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectIdFromBody) &&
                objectIdFromBody != routeFeatureId.Value)
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId does not match featureId route parameter");
                return;
            }

            featureId = routeFeatureId.Value;
        }
        else if (!long.TryParse(objectIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "objectId parameter is required");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        if (!await AuthorizeAttachmentOwnerEditAsync(
                context,
                resource.Value.Reader,
                resource.Value.Resource,
                layerId,
                featureId,
                AttributeRuleEditEvent.Delete,
                feature).ConfigureAwait(false))
        {
            return;
        }

        var attachmentIdsValue = form.TryGetValue("attachmentIds", out var formAttachmentIds)
            ? formAttachmentIds.ToString()
            : context.Request.Query.TryGetValue("attachmentIds", out var queryAttachmentIds)
                ? queryAttachmentIds.ToString()
                : null;

        if (string.IsNullOrWhiteSpace(attachmentIdsValue))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentIds parameter is required");
            return;
        }

        // Parse comma-separated attachment IDs
        var attachmentIdStrings = attachmentIdsValue.Split(',', StringSplitOptions.TrimEntries);
        var attachmentIds = new List<long>();

        foreach (var idString in attachmentIdStrings)
        {
            if (idString.Length == 0 ||
                !long.TryParse(idString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                await RouteValidationHelpers.WriteValidationErrorAsync(context, "attachmentIds parameter must contain only numeric values");
                return;
            }

            attachmentIds.Add(id);
        }

        if (attachmentIds.Count == 0)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "At least one valid attachment ID is required");
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.DeleteAttachmentsAsync(
            context,
            layerId,
            featureId,
            attachmentIds.ToArray(),
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    private static async Task HandleAttachmentInfos(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        requestedFormat = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", requestedFormat, context.RequestAborted).ConfigureAwait(false);
        if (!FeatureServerEndpoints.TryValidateOutputFormat(
                requestedFormat,
                FeatureServerEndpoints.JsonOnlyFormats,
                out _,
                out var formatError))
        {
            await StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Invalid query parameters",
                    [formatError ?? "Output format is not supported."])
                .ExecuteAsync(context);
            return;
        }

        if (!context.Request.RouteValues.TryGetValue("featureId", out var featureIdObj) ||
            !long.TryParse(featureIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Feature ID must be a valid long integer");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            resource.Value.StorageLayerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.GetAttachmentInfosAsync(
            context,
            resource.Value.StorageLayerId,
            featureId,
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    private static async Task HandleDownloadAttachment(HttpContext context)
    {
        var resource = await TryValidateLayerAccessAsync(context);
        if (resource == null)
            return;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resource.Value.Publication);
        var layerId = resource.Value.StorageLayerId;

        if (!context.Request.RouteValues.TryGetValue("featureId", out var featureIdObj) ||
            !long.TryParse(featureIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var featureId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Feature ID must be a valid long integer");
            return;
        }

        if (!context.Request.RouteValues.TryGetValue("attachmentId", out var attachmentIdObj) ||
            !long.TryParse(attachmentIdObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var attachmentId))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, "Attachment ID must be a valid long integer");
            return;
        }

        var feature = await RequireAttachmentFeatureAsync(
            context,
            resource.Value.Reader,
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            resource.Value.Resource,
            layerId,
            featureId,
            context.RequestAborted).ConfigureAwait(false);
        if (feature is null)
        {
            return;
        }

        var attachmentStore = context.RequestServices.GetRequiredService<IAttachmentStore>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();

        var result = await AttachmentHandler.DownloadAttachmentAsync(
            context,
            layerId,
            featureId,
            attachmentId,
            attachmentStore,
            logger,
            context.RequestAborted,
            feature.Value.Id);

        await result.ExecuteAsync(context);
    }

    [RequiresPublishedLayerScope]
    internal static async Task<Feature?> RequireAttachmentFeatureAsync(
        HttpContext context,
        IFeatureReader featureReader,
        IFilterExpressionService filterExpressionService,
        MetadataV2Object resource,
        int storageLayerId,
        long publicObjectId,
        CancellationToken cancellationToken)
    {
        Feature? feature;
        try
        {
            feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
                featureReader,
                filterExpressionService,
                resource,
                storageLayerId,
                publicObjectId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(context, ex.Message).ConfigureAwait(false);
            return null;
        }

        // Resolving a custom object id reads through the row query, which can still see a
        // stale default-store row. Apply the same published-source visibility check as
        // queryAttachments so a parent removed from the bound table stays hidden.
        if (feature is not null &&
            (await FilterVisibleAttachmentParentsAsync(
                featureReader,
                storageLayerId,
                [feature.Value.Id],
                validatedDefinitionExpression: null,
                cancellationToken).ConfigureAwait(false)).Length == 0)
        {
            feature = null;
        }

        if (feature is null)
        {
            await StandardErrorHelpers.CreateNotFound(context, $"Feature {publicObjectId} not found")
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return null;
        }

        return feature;
    }

    private static async Task<IFormCollection?> TryReadAttachmentFormAsync(HttpContext context)
    {
        if (context.Request.HasFormContentType)
        {
            try
            {
                return await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (Exception ex) when (MultipartBodyFailure.IsMalformedBody(ex))
            {
                var message = MultipartBodyFailure.MessageFor(ex);
                var error = MultipartBodyFailure.IsOversized(ex)
                    ? StandardErrorHelpers.CreatePayloadTooLarge(context, message)
                    : StandardErrorHelpers.CreateBadRequest(context, message);
                await error.ExecuteAsync(context);
                return null;
            }
        }

        var receivedContentType = string.IsNullOrWhiteSpace(context.Request.ContentType)
            ? "(missing)"
            : context.Request.ContentType.Split(';', 2)[0].Trim();

        await ValidationErrorHelpers.CreateUnsupportedMediaType(
            context,
            receivedContentType,
            SupportedAttachmentContentTypes).ExecuteAsync(context);
        return null;
    }

    internal readonly record struct AttachmentAccessContext(
        MetadataV2Service Service,
        MetadataV2Object Resource,
        int StorageLayerId,
        IFeatureReader Reader,
        MetadataV2Layer Publication);

    [RequiresPublishedLayerScope]
    private static async Task<bool> AuthorizeAttachmentOwnerEditAsync(
        HttpContext context,
        IFeatureReader featureReader,
        MetadataV2Object resource,
        int layerId,
        long featureId,
        AttributeRuleEditEvent editEvent,
        Feature? existingFeature = null)
    {
        var feature = existingFeature ?? await featureReader.GetAsync(layerId, featureId, context.RequestAborted)
            .ConfigureAwait(false);

        if (feature is not { } existing)
        {
            await StandardErrorHelpers.CreateNotFound(
                    context,
                    $"Feature {featureId} not found")
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return false;
        }

        if (resource.OwnerEditPolicy is not { Enabled: true } ownerPolicy)
        {
            return true;
        }

        var principal = context.User?.Identity?.IsAuthenticated == true
            ? new EditPrincipal(
                ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User),
                IsAuthenticated: true,
                IsAdmin: ServiceDataEditorAuthorization.IsAdminPrincipal(context))
            : EditPrincipal.Anonymous;
        // The feature above is the masked read used for existence. The owner check uses a
        // separate policy query and does not copy that value onto the feature.
        var decision = await OwnerEditPolicyFieldAccess.AuthorizeAsync(
            featureReader,
            layerId,
            existing.Id,
            ownerPolicy,
            editEvent,
            principal,
            context.RequestAborted).ConfigureAwait(false);
        if (decision.IsAllowed)
        {
            return true;
        }

        await StandardErrorHelpers.CreateForbidden(
                context,
                decision.Reason ?? "Edit not permitted.")
            .ExecuteAsync(context)
            .ConfigureAwait(false);
        return false;
    }

    internal static string? DescribeDeniedAttachmentAccess(
        MetadataV2Service service,
        MetadataV2Layer? publication,
        MetadataV2Object resource,
        AccessScope scope,
        AuthorizationOperation? writeOperation)
    {
        if (!FeatureServerEndpoints.ResourceSupportsAttachmentsV2(resource))
        {
            return "Attachments are not supported for this layer.";
        }

        if (scope != AccessScope.Write)
        {
            return null;
        }

        var operation = writeOperation switch
        {
            AuthorizationOperation.Insert => "Create",
            AuthorizationOperation.Update => "Update",
            AuthorizationOperation.Delete => "Delete",
            _ => null
        };
        if (operation is not null &&
            !FeatureServerEndpoints.ServiceSupportsOperationV2(service, operation, publication))
        {
            return $"{operation} edits are not enabled for this service";
        }

        return null;
    }

    private static async Task<AttachmentAccessContext?> TryValidateLayerAccessAsync(
        HttpContext context,
        AccessScope scope = AccessScope.Read,
        AuthorizationOperation? writeOperation = null)
    {
        var routeValidator = context.RequestServices.GetRequiredService<IRouteParameterValidator>();
        var serviceResult = routeValidator.ValidateServiceId(context);
        if (!serviceResult.IsValid || string.IsNullOrWhiteSpace(serviceResult.Value))
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                serviceResult.ErrorMessage ?? "Service ID is required");
            return null;
        }

        var layerResult = routeValidator.ValidateLayerId(context);
        if (!layerResult.IsValid)
        {
            await RouteValidationHelpers.WriteValidationErrorAsync(
                context,
                layerResult.ErrorMessage ?? "Layer ID must be a valid integer");
            return null;
        }

        var serviceId = serviceResult.Value!;
        var layerId = layerResult.Value;

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var logger = context.RequestServices.GetRequiredService<ILogger<AttachmentOperations>>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger,
            context.RequestAborted);
        if (!validationResult.IsValid)
        {
            await validationResult.ErrorResult!.ExecuteAsync(context);
            return null;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            AccessPolicyHelpers.DefaultOperationForScope(scope),
            service,
            context.RequestAborted).ConfigureAwait(false);
        if (accessError != null)
        {
            await accessError.ExecuteAsync(context);
            return null;
        }

        if (scope == AccessScope.Write)
        {
            // Per-operation authorization (BH3-001/BH3-014): an attachment add/update/delete
            // authorizes as Insert/Update/Delete respectively, so a grant for one attachment
            // mutation cannot authorize another. Absent a specific operation (defensive default),
            // the coarse any-write gate is used.
            var rbacError = writeOperation is { } op
                ? await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    context,
                    resource,
                    service,
                    op,
                    context.RequestAborted)
                : await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    context,
                    resource,
                    service,
                    context.RequestAborted);
            if (rbacError != null)
            {
                await rbacError.ExecuteAsync(context);
                return null;
            }
        }

        // After RBAC, so an unauthenticated caller still receives 401/403. Declared edit
        // capabilities use the same resolver as applyEdits: silence is Query-only.
        var attachmentDenial = DescribeDeniedAttachmentAccess(service, publication, resource, scope, writeOperation);
        if (attachmentDenial is not null)
        {
            await StandardErrorHelpers.CreateBadRequest(context, attachmentDenial)
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return null;
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId is null)
        {
            await StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.").ExecuteAsync(context);
            return null;
        }

        var reader = string.IsNullOrEmpty(publication.StorageBindingId)
            ? context.RequestServices.GetRequiredService<IFeatureReader>()
            : await context.RequestServices.GetRequiredService<FeatureProviderQueryRouter>()
                .ResolveReaderAsync(snapshot, service, resource, publication, storageLayerId.Value,
                    FeatureProviderReadOperation.Query, context.RequestAborted).ConfigureAwait(false);

        return new AttachmentAccessContext(service, resource, storageLayerId.Value, reader, publication);
    }

    private static bool TryParseObjectIds(
        Dictionary<string, StringValues> values,
        out long[] objectIds,
        out string? error)
    {
        objectIds = [];
        error = null;

        if (!TryGetObjectIdValues(values, out var rawValues))
        {
            error = "objectIds parameter is required";
            return false;
        }

        var tokens = new List<string>();
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var segments = raw.Split(',', StringSplitOptions.TrimEntries);
            foreach (var segment in segments)
            {
                if (segment.Length == 0)
                {
                    error = "objectIds parameter must contain only numeric values";
                    return false;
                }

                tokens.Add(segment);
            }
        }

        if (tokens.Count == 0)
        {
            error = "objectIds parameter is required";
            return false;
        }

        var parsed = new List<long>(tokens.Count);
        foreach (var token in tokens)
        {
            if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId))
            {
                error = "objectIds parameter must contain only numeric values";
                return false;
            }

            parsed.Add(objectId);
        }

        objectIds = parsed.Distinct().ToArray();
        return true;
    }

    private static bool TryParseReturnUrl(
        Dictionary<string, StringValues> values,
        out bool returnUrl,
        out string? error)
    {
        returnUrl = false;
        error = null;

        if (!values.TryGetValue("returnUrl", out var raw) &&
            !values.TryGetValue("returnurl", out raw))
        {
            return true;
        }

        var value = raw.ToString();
        if (bool.TryParse(value, out var parsedBool))
        {
            returnUrl = parsedBool;
            return true;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
        {
            returnUrl = parsedInt != 0;
            return true;
        }

        error = "returnUrl must be a boolean value";
        return false;
    }

    private static bool TryParseAttachmentFilter(
        Dictionary<string, StringValues> values,
        out AttachmentQueryFilter filter,
        out string? error)
    {
        filter = AttachmentQueryFilter.None;
        error = null;

        var attachmentTypes = SplitCsv(GetFirst(values, "attachmentTypes", "attachmenttypes"));
        var keywords = SplitCsv(GetFirst(values, "keywords"));

        long? minSize = null;
        long? maxSize = null;
        var sizeRaw = GetFirst(values, "size");
        if (!string.IsNullOrWhiteSpace(sizeRaw))
        {
            var parts = sizeRaw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2)
            {
                error = "size must be a single value or an inclusive 'lower,upper' byte range";
                return false;
            }

            if (!TryParseOptionalSize(parts[0], out minSize, out error))
            {
                return false;
            }

            if (parts.Length == 2 && !TryParseOptionalSize(parts[1], out maxSize, out error))
            {
                return false;
            }

            if (minSize.HasValue && maxSize.HasValue && minSize.Value > maxSize.Value)
            {
                error = "size lower bound must not exceed the upper bound";
                return false;
            }
        }

        filter = new AttachmentQueryFilter
        {
            AttachmentTypes = [.. attachmentTypes],
            Keywords = [.. keywords],
            MinSize = minSize,
            MaxSize = maxSize
        };

        return true;
    }

    private static bool TryParseOptionalSize(string raw, out long? size, out string? error)
    {
        size = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            error = "size bounds must be non-negative integers (bytes)";
            return false;
        }

        size = parsed;
        return true;
    }

    private static List<string> SplitCsv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private static string? GetFirst(Dictionary<string, StringValues> values, params string[] keys)
    {
        var keyIndex = 0;
        while (keyIndex < keys.Length)
        {
            if (values.TryGetValue(keys[keyIndex], out var raw) &&
                !StringValues.IsNullOrEmpty(raw))
            {
                return raw.ToString();
            }

            keyIndex++;
        }

        return null;
    }

    private static bool TryGetObjectIdValues(
        Dictionary<string, StringValues> values,
        out StringValues rawValues)
    {
        if (values.TryGetValue("objectIds", out rawValues) ||
            values.TryGetValue("objectids", out rawValues))
        {
            return true;
        }

        if (values.TryGetValue("objectId", out rawValues) ||
            values.TryGetValue("objectid", out rawValues))
        {
            return true;
        }

        rawValues = default;
        return false;
    }

    private static long? TryGetRouteLongValue(HttpContext context, string key, out string? error)
    {
        error = null;

        if (!context.Request.RouteValues.TryGetValue(key, out var value) || value == null)
        {
            return null;
        }

        if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        error = $"{key} route parameter must be a valid long integer";
        return null;
    }

    // Handlers delegate directly to AttachmentHandler methods for implementation.
}
