// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Admin;

internal readonly record struct LayerPublishReceiptData(
    int LayerId,
    (long RowsMaterialized, long RowsTotal)? Snapshot = null,
    long? MetadataRevision = null,
    int? ServiceLayerIndex = null);

internal static class LayerPublishCompletionReceipt
{
    private const string Prefix = "layer-publish:";

    internal static string Create(
        int layerId,
        (long RowsMaterialized, long RowsTotal)? snapshot,
        long? metadataRevision = null)
        => Create(new LayerPublishReceiptData(layerId, snapshot, metadataRevision));

    internal static string Create(LayerPublishReceiptData data)
    {
        var value = data.Snapshot is { } observed
            ? FormattableString.Invariant($"{Prefix}{data.LayerId}:{observed.RowsMaterialized}:{observed.RowsTotal}")
            : Prefix + data.LayerId.ToString(CultureInfo.InvariantCulture);
        if (data.MetadataRevision is > 0)
        {
            // A layer-only receipt with a revision needs a marker: an older
            // two-field numeric receipt was malformed and must stay invalid.
            value = data.Snapshot is null
                ? value + ":r" + data.MetadataRevision.Value.ToString(CultureInfo.InvariantCulture)
                : value + ":" + data.MetadataRevision.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (data.ServiceLayerIndex is >= 0)
        {
            value += ":i" + data.ServiceLayerIndex.Value.ToString(CultureInfo.InvariantCulture);
        }

        return value;
    }

    internal static (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? Read(
        ExecutionJobRecord job)
    {
        (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? legacy = null;
        foreach (var reference in job.CommittedEffectReferences.Concat(job.ArtifactReferences))
        {
            if (!reference.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var fields = reference[Prefix.Length..].Split(':');
            if (!TryStripServiceLayerIndex(ref fields, out var serviceLayerIndex))
            {
                continue;
            }

            if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var layerId) || layerId <= 0)
            {
                continue;
            }

            if (fields.Length == 1)
            {
                // Older workers recorded only the layer id. Do not infer unrecorded row counts.
                legacy ??= (layerId, null, null, null, serviceLayerIndex);
            }
            else if (fields.Length == 2 &&
                fields[1].StartsWith('r') &&
                long.TryParse(fields[1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) &&
                revision > 0)
            {
                legacy = (layerId, null, null, revision, serviceLayerIndex);
            }
            else if ((fields.Length == 3 || fields.Length == 4)
                && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var materialized)
                && long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                && materialized >= 0 && total >= materialized)
            {
                if (fields.Length == 4)
                {
                    if (!long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var richRevision) ||
                        richRevision <= 0)
                    {
                        continue;
                    }

                    return (layerId, materialized, total, richRevision, serviceLayerIndex);
                }

                return (layerId, materialized, total, null, serviceLayerIndex);
            }
        }

        return legacy;
    }

    private static bool TryStripServiceLayerIndex(ref string[] fields, out int? serviceLayerIndex)
    {
        serviceLayerIndex = null;
        if (fields.Length < 2 || !fields[^1].StartsWith('i'))
        {
            return true;
        }

        if (!int.TryParse(fields[^1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return false;
        }

        serviceLayerIndex = parsed;
        fields = fields[..^1];
        return true;
    }
}
