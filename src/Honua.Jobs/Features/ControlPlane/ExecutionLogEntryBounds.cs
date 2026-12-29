// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// Storage bounds of a job log: 2,000 entries of at most 4 KiB each, 8 MiB of payload per job.
internal static class ExecutionLogEntryBounds
{
    public const int MaxStoredEntries = 2000;
    public const int MaxEntryBytes = 4096;
    public const int MaxEventIdLength = 160;

    private const int MaxMetadataEntries = 32;
    private const int MaxMetadataKeyOrValueLength = 128;
    private const int MaxMessageLength = 384;

    private static readonly string[] CanonicalEventKeys =
    [
        "honua.event.v",
        "honua.event.kind",
        "honua.event.seq",
        "honua.event.attempt",
        "honua.event.status",
        "honua.event.exitCode"
    ];

    public static string SerializeBounded(ExecutionLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var message = entry.Message ?? string.Empty;
        var phase = entry.Phase;
        var (metadata, metadataTruncated) = BoundMetadata(entry.Metadata);
        var truncated = message.Length > MaxMessageLength || phase?.Length > MaxMetadataKeyOrValueLength || metadataTruncated;
        if (truncated)
        {
            metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);
            metadata["honua.log.truncated"] = "true";
        }

        var bounded = entry with
        {
            Message = message[..Math.Min(message.Length, MaxMessageLength)],
            Phase = phase is null ? null : phase[..Math.Min(phase.Length, MaxMetadataKeyOrValueLength)],
            Metadata = metadata
        };
        var payload = JsonSerializer.Serialize(bounded, ControlPlaneJsonContext.Default.ExecutionLogEntry);
        if (Encoding.UTF8.GetByteCount(payload) > MaxEntryBytes)
        {
            var canonical = ExtractCanonicalEventMetadata(metadata);
            canonical["honua.log.truncated"] = "true";
            bounded = bounded with
            {
                Message = "Execution log payload omitted: 4 KiB entry limit exceeded.",
                Phase = null,
                Metadata = canonical
            };
            payload = JsonSerializer.Serialize(bounded, ControlPlaneJsonContext.Default.ExecutionLogEntry);
        }

        return payload;
    }

    private static (Dictionary<string, string>? Metadata, bool Truncated) BoundMetadata(
        IReadOnlyDictionary<string, string>? source)
    {
        if (source is null)
        {
            return (null, false);
        }

        var bounded = new Dictionary<string, string>(StringComparer.Ordinal);
        var truncated = source.Count > MaxMetadataEntries;

        // Always retain canonical event keys before filling remaining slots with arbitrary keys.
        foreach (var key in CanonicalEventKeys)
        {
            if (source.TryGetValue(key, out var rawValue))
            {
                var safeValue = rawValue ?? string.Empty;
                truncated |= safeValue.Length > MaxMetadataKeyOrValueLength;
                bounded[key] = safeValue[..Math.Min(safeValue.Length, MaxMetadataKeyOrValueLength)];
            }
        }

        foreach (var pair in source)
        {
            if (pair.Key is null || pair.Key.Length > MaxMetadataKeyOrValueLength)
            {
                truncated = true;
                continue;
            }

            if (bounded.ContainsKey(pair.Key))
            {
                continue;
            }

            if (bounded.Count >= MaxMetadataEntries)
            {
                truncated = true;
                break;
            }

            var safeValue = pair.Value ?? string.Empty;
            truncated |= safeValue.Length > MaxMetadataKeyOrValueLength;
            bounded[pair.Key] = safeValue[..Math.Min(safeValue.Length, MaxMetadataKeyOrValueLength)];
        }

        return (bounded, truncated);
    }

    private static Dictionary<string, string> ExtractCanonicalEventMetadata(
        Dictionary<string, string>? metadata)
    {
        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        if (metadata is null)
        {
            return canonical;
        }

        foreach (var key in CanonicalEventKeys)
        {
            if (metadata.TryGetValue(key, out var value))
            {
                canonical[key] = value;
            }
        }

        return canonical;
    }
}
