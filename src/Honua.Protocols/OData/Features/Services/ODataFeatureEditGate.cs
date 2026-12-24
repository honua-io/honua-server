// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.OData.Services;

// OData CRUD and $batch changesets delegate to the canonical protocol edit gate and map a
// refused edit onto one OData status: 403 for an owner-policy denial, 400 for a rejected row.
internal static class ODataFeatureEditGate
{
    private const string ServiceName = "odata";
    private const string InvalidEditMessage = "Invalid OData edit request.";

    internal readonly record struct Target(int StorageLayerId, MetadataV2Object Resource, IFeatureReader Reader)
    {
        public int PublicLayerId { get; init; }

        // A $batch changeset stages each PATCH on the result of the previous one for the same entity.
        public bool UpdatesAreCumulative { get; init; }

        public HttpContext? HttpContext { get; init; }

        public IReadOnlyDictionary<long, Feature>? StoredRows { get; init; }
    }

    internal readonly record struct PreparedEdit(
        ProtocolEditGate.Target GateTarget,
        FeatureEditBatch Batch,
        EditOperationResult? Failure)
    {
        public bool IsAllowed => Failure is null;

        public int ErrorStatusCode => Failure?.ErrorCode == EditOperationResult.NotPermittedErrorCode
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status400BadRequest;

        public string ErrorMessage => Failure?.ErrorMessage ?? InvalidEditMessage;
    }

    [RequiresPublishedLayerScope]
    internal static async Task<PreparedEdit> PrepareAsync(
        Target target,
        FeatureEditBatch batch,
        CancellationToken cancellationToken)
    {
        var gateTarget = new ProtocolEditGate.Target(target.HttpContext, target.Resource)
        {
            LayerId = target.StorageLayerId,
            Reader = target.Reader,
            ServiceName = ServiceName,
            PublicLayerId = target.PublicLayerId > 0 ? target.PublicLayerId : target.StorageLayerId,
            StoredRows = target.StoredRows,
            InvalidDataFallbackMessage = InvalidEditMessage,
            AlwaysLoadUpdateSnapshots = false,
            UpdatesAreCumulative = target.UpdatesAreCumulative,
        };
        var prepared = await ProtocolEditGate.PrepareAsync(gateTarget, batch, cancellationToken).ConfigureAwait(false);
        return new(gateTarget, prepared.Batch, prepared.Ended is { } ended ? FirstFailure(ended) : null);
    }

    internal static Task RunAfterAsync(PreparedEdit prepared, FeatureEditResult result)
        => ProtocolEditGate.RunAfterAsync(prepared.GateTarget, prepared.Batch, result);

    // A refused batch is rolled back, so rows that passed carry a generic rollback failure; report the
    // row the gate actually refused.
    private static EditOperationResult FirstFailure(FeatureEditResult ended)
    {
        EditOperationResult[] results =
        [
            .. ended.CreateResults.IsDefault ? [] : ended.CreateResults,
            .. ended.UpdateResults.IsDefault ? [] : ended.UpdateResults,
            .. ended.DeleteResults.IsDefault ? [] : ended.DeleteResults,
        ];
        var failures = results.Where(static result => !result.IsSuccess).ToArray();
        var refused = Array.FindIndex(failures, static result => result.ErrorCode is FeatureEditGate.RejectedErrorCode
            or EditOperationResult.NotPermittedErrorCode);
        return refused >= 0 ? failures[refused]
            : failures.Length > 0 ? failures[0]
            : EditOperationResult.Failure(InvalidEditMessage, StatusCodes.Status400BadRequest, null);
    }
}
