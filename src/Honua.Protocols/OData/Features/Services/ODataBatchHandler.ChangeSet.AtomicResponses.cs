// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private static ImmutableArray<ODataBatchResponseItem>? TryCreateDuplicateRequestIdErrors(
        ImmutableArray<ODataBatchRequestItem> requests)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (!seen.Add(request.Id))
            {
                duplicateIds.Add(request.Id);
            }
        }

        if (duplicateIds.Count == 0)
        {
            return null;
        }

        return [.. requests.Select(request => duplicateIds.Contains(request.Id)
            ? CreateErrorResponse(request.Id, StatusCodes.Status400BadRequest, "InvalidRequest", $"Duplicate request id '{request.Id}'.")
            : CreateErrorResponse(request.Id, StatusCodes.Status424FailedDependency, "DependencyFailed", "Request failed due to atomicity group failure."))];
    }

    private sealed class AtomicCreateOutcome
    {
        public required string RequestId { get; init; }
        public required long ObjectId { get; init; }
        public required ODataBatchLayerContext Layer { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required string BaseUrl { get; init; }
        public ODataReadbackMode ReadbackMode { get; init; } = ODataReadbackMode.Full;
    }

    private sealed class AtomicUpdateOutcome
    {
        public required string RequestId { get; init; }
        public required long PersistedObjectId { get; init; }
        public required ODataBatchLayerContext Layer { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required string BaseUrl { get; init; }
        public ODataReadbackMode ReadbackMode { get; init; } = ODataReadbackMode.Full;
    }

    private static async Task<ODataReadbackMode> ResolveUpdateReadbackModeAsync(
        HttpContext context,
        ODataBatchLayerContext layer,
        CancellationToken cancellationToken)
    {
        if (layer.Service is null
            || !await AccessPolicyHelpers.IsResourceAccessibleAsync(
                context, layer.Resource, layer.Service, AuthorizationOperation.Query, cancellationToken)
                .ConfigureAwait(false))
        {
            return ODataReadbackMode.AcknowledgementOnly;
        }

        return await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                context, layer.Resource, cancellationToken)
            .ConfigureAwait(false) is not null
            ? ODataReadbackMode.Full
            : ODataReadbackMode.AcknowledgementOnly;
    }

    private sealed class AtomicGroupAccessDeniedContext
    {
        public required IEnumerable<string> RequestIds { get; init; }
        public required List<ODataBatchResponseItem> Responses { get; init; }
    }

    private static ODataBatchResponseItem CreateForbiddenResponse(string requestId)
        => CreateErrorResponse(
            requestId,
            StatusCodes.Status403Forbidden,
            "Forbidden",
            "The operation is not permitted for this resource.");

    private static void AppendAtomicAccessDeniedResponses(AtomicGroupAccessDeniedContext context)
    {
        foreach (var requestId in context.RequestIds.Where(id => !context.Responses.Any(r => r.Id == id)))
        {
            context.Responses.Add(CreateForbiddenResponse(requestId));
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataBatchResponseItem> BuildAtomicCreateResponseAsync(
        AtomicCreateOutcome outcome,
        CancellationToken cancellationToken)
    {
        var location = $"{outcome.BaseUrl}/odata/Features(LayerId={outcome.Layer.PublicLayerId},ObjectId={outcome.ObjectId})";
        var headers = new Dictionary<string, string>
        {
            ["Location"] = location,
            ["OData-EntityId"] = location,
            ["EntityId"] = location
        };

        if (outcome.ReadbackMode == ODataReadbackMode.AcknowledgementOnly)
        {
            return CreateIdentityOnlyAcknowledgement(outcome, headers);
        }

        var reloaded = await CommittedEditReadback.ReadOrFallbackAsync(
            () => outcome.Layer.Reader.GetAsync(outcome.Layer.StorageLayerId, outcome.ObjectId, cancellationToken),
            null).ConfigureAwait(false);

        if (reloaded is not { } createdFeature)
        {
            return CreateIdentityOnlyAcknowledgement(outcome, headers);
        }

        var payload = FeatureToBody(createdFeature, outcome.Layer, outcome.AxisOrder, outcome.BaseUrl, out var etag);
        headers["ETag"] = etag;

        return CreateSuccessResponse(
            outcome.RequestId, StatusCodes.Status201Created, payload, headers, storageLayerId: outcome.Layer.StorageLayerId);
    }

    // The insert already committed, so the reply names the new row. The submitted values are not echoed:
    // without a readback nothing shows which of them this caller may see.
    private static ODataBatchResponseItem CreateIdentityOnlyAcknowledgement(
        AtomicCreateOutcome outcome,
        Dictionary<string, string> headers)
    {
        var acknowledgement = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ObjectId"] = outcome.ObjectId,
            ["LayerId"] = outcome.Layer.PublicLayerId
        };
        return CreateSuccessResponse(
            outcome.RequestId, StatusCodes.Status201Created, acknowledgement, headers, storageLayerId: outcome.Layer.StorageLayerId);
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataBatchResponseItem> BuildAtomicUpdateResponseAsync(
        AtomicUpdateOutcome outcome,
        CancellationToken cancellationToken)
    {
        if (outcome.ReadbackMode == ODataReadbackMode.AcknowledgementOnly)
        {
            return CreateSuccessResponse(
                outcome.RequestId,
                StatusCodes.Status204NoContent,
                null,
                storageLayerId: outcome.Layer.StorageLayerId);
        }

        var persistedFeature = await CommittedEditReadback.ReadOrFallbackAsync(
            () => outcome.Layer.Reader.GetAsync(outcome.Layer.StorageLayerId, outcome.PersistedObjectId, cancellationToken),
            null).ConfigureAwait(false);
        if (!persistedFeature.HasValue)
        {
            return CreateSuccessResponse(
                outcome.RequestId,
                StatusCodes.Status204NoContent,
                null,
                storageLayerId: outcome.Layer.StorageLayerId);
        }

        var payload = FeatureToBody(persistedFeature.Value, outcome.Layer, outcome.AxisOrder, outcome.BaseUrl, out var etag);
        var headers = new Dictionary<string, string> { ["ETag"] = etag };

        return CreateSuccessResponse(
            outcome.RequestId,
            StatusCodes.Status200OK,
            payload,
            headers,
            storageLayerId: outcome.Layer.StorageLayerId);
    }
}
