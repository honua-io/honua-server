// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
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

    private static ODataBatchResponseItem? TryRejectUnsupportedAtomicPath(
        ODataBatchRequestItem request,
        ODataParsedPath parsed)
    {
        if (parsed.Tail != ODataPathTailKind.None &&
            !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            return CreateErrorResponse(
                request.Id,
                StatusCodes.Status405MethodNotAllowed,
                "MethodNotAllowed",
                "Only GET is supported for $ref and $value requests.");
        }

        if (parsed.Kind == ODataResourceKind.Feature &&
            request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            return CreateErrorResponse(
                request.Id,
                StatusCodes.Status405MethodNotAllowed,
                "MethodNotAllowed",
                $"Method {request.Method} is not supported for '{request.Url}'.");
        }

        return null;
    }

    private readonly record struct AtomicWriteFailureSpec(string DefaultCode, string FallbackMessage);

    private static readonly AtomicWriteFailureSpec CreateFailureSpec = new("CreateFailed", "Create operation failed.");
    private static readonly AtomicWriteFailureSpec UpdateFailureSpec = new("UpdateFailed", "Update operation failed.");
    private static readonly AtomicWriteFailureSpec DeleteFailureSpec = new("DeleteFailed", "Delete operation failed.");

    private static ODataBatchResponseItem CreateWriteFailureResponse(
        string requestId,
        EditOperationResult row,
        AtomicWriteFailureSpec failure)
    {
        var status = EditOperationFailureStatus.Of(row);
        if (status == EditOperationFailureStatus.DatabaseUnavailableStatus)
        {
            return CreateErrorResponse(requestId, status, "ServiceUnavailable", ExceptionMapper.InterruptedWriteDetail);
        }

        var code = status switch
        {
            StatusCodes.Status403Forbidden => "Forbidden",
            StatusCodes.Status404NotFound => "NotFound",
            StatusCodes.Status409Conflict => "Conflict",
            StatusCodes.Status424FailedDependency => "DependencyFailed",
            >= StatusCodes.Status500InternalServerError => "InternalError",
            _ => failure.DefaultCode,
        };
        var message = EditOperationFailureStatus.IsServerFailure(status)
            ? failure.FallbackMessage
            : row.ErrorMessage ?? failure.FallbackMessage;
        return CreateErrorResponse(requestId, status, code, message);
    }

    private ODataBatchResponseItem HandleAtomicPrepareException(string requestId, Exception ex)
    {
        if (ex is ArgumentException or FormatException or JsonException or NotSupportedException)
        {
            Log.BatchRequestParseFailed(_logger, requestId, ex);
            return CreateErrorResponse(requestId, StatusCodes.Status400BadRequest, "InvalidRequest", "Failed to parse request.");
        }

        Log.BatchSingleRequestFailed(_logger, requestId, ex);
        return ExceptionMapper.ExplainsFailedWrite(ex)
            ? CreateExplainedFailureResponse(requestId, ExceptionMapper.Map(ex))
            : CreateErrorResponse(
                requestId,
                StatusCodes.Status500InternalServerError,
                "InternalError",
                "An error occurred while processing the request.");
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

    private static Dictionary<string, string> CreateLocationHeaders(AtomicCreateOutcome outcome)
    {
        var location = $"{outcome.BaseUrl}/odata/Features(LayerId={outcome.Layer.PublicLayerId},ObjectId={outcome.ObjectId})";
        return new Dictionary<string, string>
        {
            ["Location"] = location,
            ["OData-EntityId"] = location,
            ["EntityId"] = location
        };
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataBatchResponseItem> BuildAtomicCreateResponseAsync(
        AtomicCreateOutcome outcome,
        CancellationToken cancellationToken)
    {
        var headers = CreateLocationHeaders(outcome);
        if (outcome.ReadbackMode == ODataReadbackMode.AcknowledgementOnly)
        {
            return CreateIdentityOnlyAcknowledgement(outcome, headers);
        }

        var reloaded = await CommittedEditReadback.ReadOrFallbackAsync(
            () => outcome.Layer.Reader.GetAsync(outcome.Layer.StorageLayerId, outcome.ObjectId, cancellationToken),
            null).ConfigureAwait(false);
        return reloaded is { } createdFeature
            ? FormatCommittedCreateResponse(outcome, createdFeature, cancellationToken)
            : CreateIdentityOnlyAcknowledgement(outcome, headers);
    }

    private ODataBatchResponseItem FormatCommittedCreateResponse(
        AtomicCreateOutcome outcome,
        Feature createdFeature,
        CancellationToken cancellationToken)
    {
        var headers = CreateLocationHeaders(outcome);
        try
        {
            var payload = FeatureToBody(createdFeature, outcome.Layer, outcome.AxisOrder, outcome.BaseUrl, out var etag);
            headers["ETag"] = etag;
            return CreateSuccessResponse(
                outcome.RequestId, StatusCodes.Status201Created, payload, headers, storageLayerId: outcome.Layer.StorageLayerId);
        }
        // Intentional broad catch: the insert has already committed; log and fall back to
        // an identity acknowledgement so callers never see 500 TransactionFailed and retry.
        catch (Exception ex) when (IsHandledBatchException(ex, cancellationToken))
        {
            Log.BatchSingleRequestFailed(_logger, outcome.RequestId, ex);
            return CreateIdentityOnlyAcknowledgement(outcome, headers);
        }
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

    private static ODataBatchResponseItem CreateNoContentUpdateResponse(AtomicUpdateOutcome outcome)
        => CreateSuccessResponse(
            outcome.RequestId,
            StatusCodes.Status204NoContent,
            null,
            storageLayerId: outcome.Layer.StorageLayerId);

    [RequiresPublishedLayerScope]
    private async Task<ODataBatchResponseItem> BuildAtomicUpdateResponseAsync(
        AtomicUpdateOutcome outcome,
        CancellationToken cancellationToken)
    {
        if (outcome.ReadbackMode == ODataReadbackMode.AcknowledgementOnly)
        {
            return CreateNoContentUpdateResponse(outcome);
        }

        var persistedFeature = await CommittedEditReadback.ReadOrFallbackAsync(
            () => outcome.Layer.Reader.GetAsync(outcome.Layer.StorageLayerId, outcome.PersistedObjectId, cancellationToken),
            null).ConfigureAwait(false);
        return persistedFeature.HasValue
            ? FormatCommittedUpdateResponse(outcome, persistedFeature.Value, cancellationToken)
            : CreateNoContentUpdateResponse(outcome);
    }

    private ODataBatchResponseItem FormatCommittedUpdateResponse(
        AtomicUpdateOutcome outcome,
        Feature persistedFeature,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = FeatureToBody(persistedFeature, outcome.Layer, outcome.AxisOrder, outcome.BaseUrl, out var etag);
            var headers = new Dictionary<string, string> { ["ETag"] = etag };
            return CreateSuccessResponse(
                outcome.RequestId, StatusCodes.Status200OK, payload, headers, storageLayerId: outcome.Layer.StorageLayerId);
        }
        // Intentional broad catch: the update has already committed; log and fall back to
        // 204 No Content so callers never see 500 TransactionFailed and retry.
        catch (Exception ex) when (IsHandledBatchException(ex, cancellationToken))
        {
            Log.BatchSingleRequestFailed(_logger, outcome.RequestId, ex);
            return CreateNoContentUpdateResponse(outcome);
        }
    }
}
