// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private sealed class AtomicCreateOutcome
    {
        public required string RequestId { get; init; }
        public required long ObjectId { get; init; }
        public required Feature SubmittedFeature { get; init; }
        public required ODataBatchLayerContext Layer { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required string BaseUrl { get; init; }
    }

    private sealed class AtomicUpdateOutcome
    {
        public required string RequestId { get; init; }
        public required long PersistedObjectId { get; init; }
        public required ODataBatchLayerContext Layer { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required string BaseUrl { get; init; }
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
        var (reloaded, readbackDenied) = await TryReloadCreatedFeatureAsync(outcome, cancellationToken).ConfigureAwait(false);
        var location = $"{outcome.BaseUrl}/odata/Features(LayerId={outcome.Layer.PublicLayerId},ObjectId={outcome.ObjectId})";
        var headers = new Dictionary<string, string>
        {
            ["Location"] = location,
            ["OData-EntityId"] = location,
            ["EntityId"] = location
        };

        if (readbackDenied)
        {
            return CreateDeniedCreateAcknowledgement(outcome, headers);
        }

        var createdFeature = reloaded ?? (outcome.SubmittedFeature with { Id = outcome.ObjectId });
        var payload = FeatureToBody(createdFeature, outcome.Layer, outcome.AxisOrder, outcome.BaseUrl, out var etag);
        if (reloaded is null)
        {
            payload.Remove("@odata.etag");
        }
        else
        {
            headers["ETag"] = etag;
        }

        return CreateSuccessResponse(
            outcome.RequestId, StatusCodes.Status201Created, payload, headers, storageLayerId: outcome.Layer.StorageLayerId);
    }

    // The insert already committed. Acknowledge the new identity only
    // when readback is denied so masked or refused attributes are never
    // echoed from the submitted payload.
    private static ODataBatchResponseItem CreateDeniedCreateAcknowledgement(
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
    private static async Task<(Feature? Feature, bool Denied)> TryReloadCreatedFeatureAsync(
        AtomicCreateOutcome outcome,
        CancellationToken cancellationToken)
    {
        try
        {
            var feature = await outcome.Layer.Reader
                .GetAsync(outcome.Layer.StorageLayerId, outcome.ObjectId, cancellationToken)
                .ConfigureAwait(false);
            return (feature, false);
        }
        catch (ResourceAccessDeniedException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, false);
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataBatchResponseItem> BuildAtomicUpdateResponseAsync(
        AtomicUpdateOutcome outcome,
        CancellationToken cancellationToken)
    {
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
