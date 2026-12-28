// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Layers of one upload commit separately, so each committed layer is recorded under a key built from the
// replica's upload cursor and that layer's own edits. A retry cut off after some layers committed, or a
// resend that corrects only a rejected layer, replays the committed layers instead of inserting them again.
internal sealed class ReplicaUploadLayerReceipts
{
    private readonly DistributedReplicaUploadIdempotencyStore _store;
    private readonly Dictionary<int, LayerReceiptKey> _keys;

    private ReplicaUploadLayerReceipts(
        DistributedReplicaUploadIdempotencyStore store,
        Dictionary<int, LayerReceiptKey> keys,
        Dictionary<int, ReplicaUploadRecord> recorded)
    {
        _store = store;
        _keys = keys;
        Recorded = recorded;
    }

    internal IReadOnlyDictionary<int, ReplicaUploadRecord> Recorded { get; }

    internal static async Task<ReplicaUploadLayerReceipts> LoadAsync(
        DistributedReplicaUploadIdempotencyStore store,
        ReplicaUploadLayerReceiptScope scope,
        CancellationToken cancellationToken)
    {
        var keys = scope.Request.LayerEdits.ToDictionary(
            layer => layer.PublicLayerId,
            layer => BuildKey(scope, layer));
        var recorded = new Dictionary<int, ReplicaUploadRecord>();
        foreach (var (layerId, key) in keys)
        {
            var record = await store.TryGetAsync(key.Scope, cancellationToken).ConfigureAwait(false);
            if (record is not null && string.Equals(record.Fingerprint, key.Fingerprint, StringComparison.Ordinal))
            {
                recorded[layerId] = record;
            }
        }

        return new ReplicaUploadLayerReceipts(store, keys, recorded);
    }

    internal ImmutableArray<ReplicaUploadLayerEdits> Unrecorded(ImmutableArray<ReplicaUploadLayerEdits> layerEdits)
        => [.. layerEdits.Where(layer => !Recorded.ContainsKey(layer.PublicLayerId))];

    internal async Task<string?> TryReserveAsync(int publicLayerId, CancellationToken cancellationToken)
        => _keys.TryGetValue(publicLayerId, out var key)
            ? await _store.TryReserveAsync(key.Scope, cancellationToken).ConfigureAwait(false)
            : null;

    internal Task<bool> RecordAsync(int publicLayerId, string reservationToken, LayerOutcome outcome)
        => _store.RecordAsync(_keys[publicLayerId].Scope, reservationToken, RecordFor(publicLayerId, outcome));

    internal EditReceiptClaim ClaimReceipt(int publicLayerId, string reservationToken)
        => _store.ClaimReceipt(_keys[publicLayerId].Scope, reservationToken, _keys[publicLayerId].Fingerprint);

    internal ReadOnlyMemory<byte> Encode(int publicLayerId, LayerOutcome outcome)
        => DistributedReplicaUploadIdempotencyStore.Encode(RecordFor(publicLayerId, outcome));

    private ReplicaUploadRecord RecordFor(int publicLayerId, LayerOutcome outcome)
    {
        var result = outcome.Result;
        return new ReplicaUploadRecord
        {
            Fingerprint = _keys[publicLayerId].Fingerprint,
            Failed = result.Failed,
            FailureDetails = result.FailureDetails.IsDefaultOrEmpty ? null : [.. result.FailureDetails],
            AppliedAdds = result.AppliedAdds,
            AppliedUpdates = result.AppliedUpdates,
            AppliedDeletes = result.AppliedDeletes,
            AddResults = outcome.AddResults is { } addResults ? [addResults] : null,
            EditResults = outcome.EditResults is { } editResults ? [editResults] : null
        };
    }

    internal Task ReleaseAsync(int publicLayerId, string reservationToken)
        => _store.ReleaseAsync(_keys[publicLayerId].Scope, reservationToken);

    private static LayerReceiptKey BuildKey(ReplicaUploadLayerReceiptScope scope, ReplicaUploadLayerEdits layer)
    {
        var fingerprint = ComputeLayerFingerprint(scope.Request, layer);
        // Keyed requests must never share a layer receipt with another request carrying identical edits.
        // Keyless retries keep the content-and-cursor key so fixing one rejected layer still replays committed ones.
        var uploadKey = scope.Upload.UploadKey.StartsWith("key:", StringComparison.Ordinal)
            ? string.Create(CultureInfo.InvariantCulture,
                $"layer:{layer.PublicLayerId}:{scope.Upload.UploadKey}:{fingerprint}:{scope.UploadCursor}")
            : string.Create(CultureInfo.InvariantCulture,
                $"layer:{layer.PublicLayerId}:{fingerprint}:{scope.UploadCursor}");
        return new LayerReceiptKey(scope.Upload with { UploadKey = uploadKey }, fingerprint);
    }

    // A layer's edits apply the same way in upload and bidirectional calls, so the direction is not part of its key.
    private static string ComputeLayerFingerprint(ReplicaSyncRequest request, ReplicaUploadLayerEdits layer)
    {
        var material = new StringBuilder()
            .Append(request.RollbackOnFailure ? "rollback" : "best-effort").Append('\n')
            .Append(request.LastWriteWins ? "lastWriteWins" : "manualReview").Append('\n')
            .Append(layer.PublicLayerId);
        foreach (var edit in layer.Edits.IsDefault ? [] : layer.Edits)
        {
            material.Append('\n').Append((int)edit.Kind).Append(':').Append(edit.ObjectId).Append(':');
            if (edit.Payload is GeoServicesFeature feature)
            {
                material.Append(JsonSerializer.Serialize(feature, FeatureServerJsonContext.Default.GeoServicesFeature));
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString())));
    }

    internal readonly record struct LayerOutcome(
        ReplicaLayerApplyResult Result,
        ServiceLayerEditResult? AddResults,
        ServiceLayerEditResult? EditResults = null);

    private readonly record struct LayerReceiptKey(ReplicaUploadIdempotencyScope Scope, string Fingerprint);
}

internal sealed record ReplicaUploadLayerReceiptScope(
    ReplicaUploadIdempotencyScope Upload,
    long UploadCursor,
    ReplicaSyncRequest Request);
