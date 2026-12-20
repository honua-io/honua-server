// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.Core.Features.AuditLog.Abstractions;

// Written by retention before it removes the rows below the resume row. The verifier accepts a chain whose first row
// is not the genesis only when a marker names a resume row at or after it, and that row appears as recorded.
public sealed record AuditChainRetentionMarker
{
    public const string Action = "audit.chain.retention_pruned";

    public const string ResourceType = "audit-chain";

    public const string Schema = "honua.audit-chain-retention/v1";

    public long MarkerAuditId { get; init; }

    public required long ResumeAuditId { get; init; }

    public required string ResumeEntryHash { get; init; }

    public string ResourceId
        => string.Create(CultureInfo.InvariantCulture, $"retention:{ResumeAuditId}");

    public string ToDetails()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            writer.WriteNumber("resumeAuditId", ResumeAuditId);
            writer.WriteString("resumeEntryHash", ResumeEntryHash);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static AuditChainRetentionMarker? TryParse(long markerAuditId, string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(details);
            return ParseElement(markerAuditId, document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AuditChainRetentionMarker? ParseElement(long markerAuditId, JsonElement root)
        => root.ValueKind == JsonValueKind.Object
           && AuditChainJson.TryGetString(root, "schema", out var schema)
           && string.Equals(schema, Schema, StringComparison.Ordinal)
           && AuditChainJson.TryGetInt64(root, "resumeAuditId", out var resumeAuditId)
           && AuditChainJson.TryGetString(root, "resumeEntryHash", out var resumeEntryHash)
           && resumeAuditId < markerAuditId
            ? new AuditChainRetentionMarker
            {
                MarkerAuditId = markerAuditId,
                ResumeAuditId = resumeAuditId,
                ResumeEntryHash = resumeEntryHash,
            }
            : null;
}
