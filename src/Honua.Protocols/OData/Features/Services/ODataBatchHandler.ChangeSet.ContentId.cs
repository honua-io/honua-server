// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private sealed class AtomicContentIdState
    {
        public Dictionary<string, (int LayerId, int CreateIndex)> CreatedByContentId { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DeletedCreateIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<(string RequestId, string Method)>> FollowUpsByCreateId { get; } = new(StringComparer.Ordinal);

        public void RecordCreate(string requestId, int layerId, int createIndex)
            => CreatedByContentId[requestId] = (layerId, createIndex);

        public void AddFollowUp(string createId, string requestId, string method)
        {
            if (!FollowUpsByCreateId.TryGetValue(createId, out var list))
            {
                list = [];
                FollowUpsByCreateId[createId] = list;
            }

            list.Add((requestId, method));
        }
    }

    private sealed class AtomicContentIdContext
    {
        public required HttpContext HttpContext { get; init; }
        public required AtomicContentIdState State { get; init; }
        public required Dictionary<int, List<(string requestId, Feature feature, bool geometryChanged)>> CreateRequests { get; init; }
        public required Dictionary<(int layerId, string normalizedMethod), ODataBatchLayerContext> LayerCache { get; init; }
        public required Dictionary<int, ODataBatchLayerContext> LayerMetaCache { get; init; }
    }

    private async Task<ODataBatchResponseItem?> ApplyAtomicContentIdReferenceAsync(
        AtomicContentIdContext ctx,
        ODataBatchRequestItem request,
        CancellationToken cancellationToken)
    {
        var (target, refToken, targetError) = ResolveAtomicContentIdTarget(ctx.State, request);
        if (targetError is not null)
        {
            return targetError;
        }

        var method = request.Method.ToUpperInvariant();
        if (method is not ("PATCH" or "PUT" or "DELETE"))
        {
            return CreateErrorResponse(
                request.Id, 405, "MethodNotAllowed", $"Method '{request.Method}' is not supported for Content-ID references in atomicity groups.");
        }

        var (layer, authError) = await ResolveAtomicContentIdLayerAsync(ctx, (target.LayerId, request.Id, method), cancellationToken).ConfigureAwait(false);
        if (authError is not null || layer is null)
        {
            return authError;
        }

        if (method == "DELETE")
        {
            ctx.State.DeletedCreateIds.Add(refToken);
            ctx.State.AddFollowUp(refToken, request.Id, method);
            return null;
        }

        return await ApplyAtomicContentIdUpdateAsync(ctx, (target, refToken, request, layer), cancellationToken).ConfigureAwait(false);
    }

    private static ((int LayerId, int CreateIndex) Target, string RefToken, ODataBatchResponseItem? Error) ResolveAtomicContentIdTarget(
        AtomicContentIdState state,
        ODataBatchRequestItem request)
    {
        var refToken = request.Url.Trim()[1..];
        if (string.IsNullOrWhiteSpace(refToken) || refToken.Contains('/', StringComparison.Ordinal))
        {
            return (default, refToken, CreateErrorResponse(
                request.Id, 400, "InvalidRequest", "Unsupported Content-ID reference inside atomicity group."));
        }

        if (!state.CreatedByContentId.TryGetValue(refToken, out var target))
        {
            return (default, refToken, CreateErrorResponse(
                request.Id, 400, "InvalidRequest", $"Unknown Content-ID reference '${refToken}' in atomicity group."));
        }

        if (state.DeletedCreateIds.Contains(refToken))
        {
            return (default, refToken, CreateErrorResponse(
                request.Id, 404, "NotFound", $"Feature created by '${refToken}' was deleted earlier in this atomicity group."));
        }

        return (target, refToken, null);
    }

    private async Task<(ODataBatchLayerContext? Layer, ODataBatchResponseItem? Error)> ResolveAtomicContentIdLayerAsync(
        AtomicContentIdContext ctx,
        (int LayerId, string RequestId, string Method) op,
        CancellationToken cancellationToken)
    {
        if (ctx.LayerCache.TryGetValue((op.LayerId, op.Method), out var cached))
        {
            return (cached, null);
        }

        var resolved = await ResolveBatchLayerContextAsync(ctx.HttpContext, op.RequestId, op.LayerId, op.Method, cancellationToken).ConfigureAwait(false);
        if (resolved.Error is not null || resolved.Layer is null)
        {
            return (null, resolved.Error);
        }

        ctx.LayerCache[(op.LayerId, op.Method)] = resolved.Layer;
        ctx.LayerMetaCache[op.LayerId] = resolved.Layer;
        return (resolved.Layer, null);
    }

    private async Task<ODataBatchResponseItem?> ApplyAtomicContentIdUpdateAsync(
        AtomicContentIdContext ctx,
        ((int LayerId, int CreateIndex) Target, string RefToken, ODataBatchRequestItem Request, ODataBatchLayerContext Layer) item,
        CancellationToken cancellationToken)
    {
        if (item.Request.Body is null)
        {
            return CreateErrorResponse(item.Request.Id, 400, "InvalidRequest", "Request body is required for update operations.");
        }

        var createList = ctx.CreateRequests[item.Target.LayerId];
        var (createId, currentFeature, currentGeomChanged) = createList[item.Target.CreateIndex];
        var isPatch = item.Request.Method.Equals("PATCH", StringComparison.OrdinalIgnoreCase);
        var updated = await CreateFeatureFromBodyAsync(
            item.Request.Body,
            item.Layer,
            existing: isPatch ? currentFeature : null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var geomChanged = currentGeomChanged || TryGetGeometrySpecified(item.Request.Body);
        createList[item.Target.CreateIndex] = (createId, updated, geomChanged);
        ctx.State.AddFollowUp(item.RefToken, item.Request.Id, item.Request.Method.ToUpperInvariant());
        return null;
    }

    private async Task<(bool Handled, ODataBatchResponseItem? Error)> TryHandleAtomicRequestPrefixAsync(
        AtomicContentIdContext ctx,
        ODataBatchRequestItem request,
        CancellationToken cancellationToken)
    {
        if (request.If.HasValue && request.If.Value.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined))
        {
            return (true, CreateErrorResponse(
                request.Id, 400, "InvalidRequest", "Conditional 'if' members in batch requests are not supported."));
        }

        if (request.Url.TrimStart().StartsWith('$'))
        {
            return (true, await ApplyAtomicContentIdReferenceAsync(ctx, request, cancellationToken).ConfigureAwait(false));
        }

        return (false, null);
    }

    private static List<(string requestId, Feature feature, bool geometryChanged)>? FilterPendingCreates(
        Dictionary<int, List<(string requestId, Feature feature, bool geometryChanged)>> createRequests,
        AtomicContentIdState state,
        (int LayerId, string BaseUrl, int PublicLayerId, List<ODataBatchResponseItem> Responses) target)
    {
        if (!createRequests.TryGetValue(target.LayerId, out var rawLayerCreates))
        {
            return null;
        }

        if (state.DeletedCreateIds.Count == 0)
        {
            return rawLayerCreates;
        }

        foreach (var (deletedId, _, _) in rawLayerCreates.Where(c => state.DeletedCreateIds.Contains(c.requestId)))
        {
            target.Responses.Add(CreateSuccessResponse(deletedId, StatusCodes.Status201Created, null));
            AppendAtomicFollowUpResponses(state, (deletedId, null, target.BaseUrl, target.PublicLayerId), target.Responses);
        }

        return rawLayerCreates.Where(c => !state.DeletedCreateIds.Contains(c.requestId)).ToList();
    }

    private static void AppendAtomicFollowUpResponses(
        AtomicContentIdState state,
        (string CreateRequestId, long? ObjectId, string BaseUrl, int PublicLayerId) outcome,
        List<ODataBatchResponseItem> responses)
    {
        if (!state.FollowUpsByCreateId.TryGetValue(outcome.CreateRequestId, out var followUps))
        {
            return;
        }

        var headers = outcome.ObjectId.HasValue
            ? new Dictionary<string, string>
            {
                ["Location"] = $"{outcome.BaseUrl}/odata/Features(LayerId={outcome.PublicLayerId},ObjectId={outcome.ObjectId.Value})"
            }
            : null;
        foreach (var (requestId, _) in followUps)
        {
            responses.Add(CreateSuccessResponse(requestId, StatusCodes.Status204NoContent, null, headers));
        }
    }
}
