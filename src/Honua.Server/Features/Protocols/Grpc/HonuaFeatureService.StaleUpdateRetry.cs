// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;

namespace Honua.Server.Features.Protocols.Grpc;

// Every update is guarded by the token of the snapshot it was merged and validated against. A gRPC
// caller cannot send a precondition, so an update-only batch that loses that race is replayed under
// the same stale-snapshot policy as GeoServices applyEdits.
internal sealed partial class HonuaFeatureService
{
    [RequiresPublishedLayerScope]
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
            if (!IsUpdateOnly(prepared.Gate.Written) || !StaleSnapshotRetry.ShouldRetry(attempt, result))
            {
                return (prepared, result);
            }

            await StaleSnapshotRetry.DelayBeforeRetryAsync(attempt, call.Context.CancellationToken).ConfigureAwait(false);
            prepared = await PrepareGrpcTargetsAsync(untargeted, stamp).ConfigureAwait(false);
        }
    }

    private static bool IsUpdateOnly(FeatureEditBatch written)
        => written.Creates.IsDefaultOrEmpty && written.Deletes.IsDefaultOrEmpty;
}
