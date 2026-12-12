// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Server.Features.Protocols.Grpc;

// Every update is guarded by the token of the snapshot it was merged and validated against. A gRPC
// caller cannot send a precondition, so a stale snapshot means another writer got there first:
// re-read, merge and validate again until the write lands, as GeoServices applyEdits does, so the
// last unconditional writer wins. Only an update-only batch that committed nothing is replayed.
internal sealed partial class HonuaFeatureService
{
    private const int MaxStaleUpdateAttempts = 16;

    private static readonly TimeSpan StaleUpdateBackoffStep = TimeSpan.FromMilliseconds(5);

    private async Task<(PreparedGrpcEdit Prepared, FeatureEditResult Result)> WriteUnkeyedEditAsync(
        PreparedGrpcEdit untargeted,
        PreparedGrpcEdit prepared,
        EditorTrackingStamp stamp)
    {
        var call = untargeted.Call;
        for (var attempt = 1; ; attempt++)
        {
            // Each attempt consumes the scope's per-row change flags, so every write gets a fresh one.
            using var outboxScope = FeatureMutationOutboxScope.BeginIfNotNull(
                await ResolveEditOutboxAsync(prepared).ConfigureAwait(false));
            var result = await _featureWriter.ApplyEditsAsync(
                call.Layer.StorageLayerId,
                prepared.Gate!.Written,
                call.Context.CancellationToken).ConfigureAwait(false);
            if (attempt >= MaxStaleUpdateAttempts || !IsReplayableStaleUpdate(prepared.Gate.Written, result))
            {
                return (prepared, result);
            }

            await Task.Delay(StaleUpdateBackoffStep * attempt, call.Context.CancellationToken).ConfigureAwait(false);
            prepared = await PrepareGrpcTargetsAsync(untargeted, stamp).ConfigureAwait(false);
        }
    }

    private static bool IsReplayableStaleUpdate(FeatureEditBatch written, FeatureEditResult result)
        => written.Creates.IsDefaultOrEmpty
            && written.Deletes.IsDefaultOrEmpty
            && !result.MayHaveCommitted
            && EditOperationResult.AnyPreconditionFailure(result.UpdateResults);
}
