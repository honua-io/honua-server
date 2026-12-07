// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Admin;

internal readonly record struct LayerPublishReceiptData
{
    public required int LayerId { get; init; }
    public (long RowsMaterialized, long RowsTotal)? Snapshot { get; init; }
    public long? MetadataRevision { get; init; }
    public int? ServiceLayerIndex { get; init; }
}

internal static class LayerPublishCompletionReceipt
{
    private const string Prefix = "layer-publish:";
    private const string ServiceLayerIndexPrefix = "layer-publish-index:";

    internal static string Create(
        int layerId,
        (long RowsMaterialized, long RowsTotal)? snapshot,
        long? metadataRevision = null)
        => Create(new LayerPublishReceiptData
        {
            LayerId = layerId,
            Snapshot = snapshot,
            MetadataRevision = metadataRevision,
        });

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

        return value;
    }

    internal static string CreateServiceLayerIndexReference(int serviceLayerIndex)
        => ServiceLayerIndexPrefix + serviceLayerIndex.ToString(CultureInfo.InvariantCulture);

    internal static (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? Read(
        ExecutionJobRecord job)
    {
        var references = job.CommittedEffectReferences.Concat(job.ArtifactReferences).ToArray();
        var separateIndex = ReadServiceLayerIndex(references);
        (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? legacy = null;
        foreach (var reference in references)
        {
            if (!reference.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var parsed = ParseReceipt(reference[Prefix.Length..], separateIndex);
            if (parsed is null)
            {
                continue;
            }

            if (parsed.Value.RowsMaterialized is not null)
            {
                return parsed;
            }

            legacy = parsed.Value.MetadataRevision is not null ? parsed : (legacy ?? parsed);
        }

        return legacy;
    }

    private static (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? ParseReceipt(
        string body,
        int? separateIndex)
    {
        var stripped = StripServiceLayerIndex(body.Split(':'));
        if (stripped is null)
        {
            return null;
        }

        var (fields, inlineIndex) = stripped.Value;
        var serviceLayerIndex = inlineIndex ?? separateIndex;
        if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var layerId) || layerId <= 0)
        {
            return null;
        }

        if (fields.Length == 1)
        {
            return (layerId, null, null, null, serviceLayerIndex);
        }

        if (fields.Length == 2
            && fields[1].StartsWith('r')
            && long.TryParse(fields[1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            && revision > 0)
        {
            return (layerId, null, null, revision, serviceLayerIndex);
        }

        return ParseSnapshotReceipt(fields, layerId, serviceLayerIndex);
    }

    private static (int LayerId, long? RowsMaterialized, long? RowsTotal, long? MetadataRevision, int? ServiceLayerIndex)? ParseSnapshotReceipt(
        string[] fields,
        int layerId,
        int? serviceLayerIndex)
    {
        if ((fields.Length != 3 && fields.Length != 4)
            || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var materialized)
            || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            || materialized < 0
            || total < materialized)
        {
            return null;
        }

        if (fields.Length == 4)
        {
            if (!long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var richRevision) || richRevision <= 0)
            {
                return null;
            }

            return (layerId, materialized, total, richRevision, serviceLayerIndex);
        }

        return (layerId, materialized, total, null, serviceLayerIndex);
    }

    private static int? ReadServiceLayerIndex(string[] references)
    {
        foreach (var reference in references)
        {
            if (reference.StartsWith(ServiceLayerIndexPrefix, StringComparison.Ordinal)
                && int.TryParse(
                    reference.AsSpan(ServiceLayerIndexPrefix.Length),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsed)
                && parsed >= 0)
            {
                return parsed;
            }
        }

        return null;
    }

    private static (string[] Fields, int? ServiceLayerIndex)? StripServiceLayerIndex(string[] fields)
    {
        if (fields.Length < 2 || !fields[^1].StartsWith('i'))
        {
            return (fields, null);
        }

        if (!int.TryParse(fields[^1].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return null;
        }

        return (fields[..^1], parsed);
    }
}
