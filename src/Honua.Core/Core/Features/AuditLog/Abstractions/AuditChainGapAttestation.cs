// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.Core.Features.AuditLog.Abstractions;

// The verifier accepts an unhashed run only when this declaration matches the stored rows exactly, and existing rows are never rewritten.
public sealed record AuditChainGapAttestation
{
    public const string Action = "audit.chain.gap_attested";

    public const string ResourceType = "audit-chain";

    public const string Schema = "honua.audit-chain-gap/v1";

    public long AttestationAuditId { get; init; }

    public required long AnchorAuditId { get; init; }

    public required string AnchorEntryHash { get; init; }

    public required long GapFirstAuditId { get; init; }

    public required long GapLastAuditId { get; init; }

    public required long GapRowCount { get; init; }

    public required long ResumeAuditId { get; init; }

    public string? ResumePreviousHash { get; init; }

    public string? GapLastEntryHash { get; init; }

    public required string Reason { get; init; }

    public string ToDetails()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            writer.WriteNumber("anchorAuditId", AnchorAuditId);
            writer.WriteString("anchorEntryHash", AnchorEntryHash);
            writer.WriteNumber("gapFirstAuditId", GapFirstAuditId);
            writer.WriteNumber("gapLastAuditId", GapLastAuditId);
            writer.WriteNumber("gapRowCount", GapRowCount);
            writer.WriteNumber("resumeAuditId", ResumeAuditId);
            if (ResumePreviousHash is null)
            {
                writer.WriteNull("resumePreviousHash");
            }
            else
            {
                writer.WriteString("resumePreviousHash", ResumePreviousHash);
            }

            if (GapLastEntryHash is not null)
            {
                writer.WriteString("gapLastEntryHash", GapLastEntryHash);
            }

            writer.WriteString("reason", Reason);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static AuditChainGapAttestation? TryParse(long attestationAuditId, string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(details);
            return ParseElement(attestationAuditId, document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AuditChainGapAttestation? ParseElement(long attestationAuditId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetString(root, "schema", out var schema)
            || !string.Equals(schema, Schema, StringComparison.Ordinal)
            || !TryGetString(root, "anchorEntryHash", out var anchorEntryHash)
            || !root.TryGetProperty("resumePreviousHash", out var resumePrevious)
            || !TryGetString(root, "reason", out var reason)
            || ParseGapBounds(root) is not { } bounds)
        {
            return null;
        }

        var (hasValidGapLast, gapLastEntryHash) = ReadOptionalNonEmptyString(root, "gapLastEntryHash");
        if (!hasValidGapLast)
        {
            return null;
        }

        var attestation = new AuditChainGapAttestation
        {
            AttestationAuditId = attestationAuditId,
            AnchorAuditId = bounds.AnchorAuditId,
            AnchorEntryHash = anchorEntryHash,
            GapFirstAuditId = bounds.GapFirstAuditId,
            GapLastAuditId = bounds.GapLastAuditId,
            GapRowCount = bounds.GapRowCount,
            ResumeAuditId = bounds.ResumeAuditId,
            ResumePreviousHash = ParseResumePreviousHash(resumePrevious),
            GapLastEntryHash = gapLastEntryHash,
            Reason = reason,
        };

        return attestation.IsConsistent() ? attestation : null;
    }

    private static GapBounds? ParseGapBounds(JsonElement root)
        => TryGetInt64(root, "anchorAuditId", out var anchorAuditId)
           && TryGetInt64(root, "gapFirstAuditId", out var gapFirst)
           && TryGetInt64(root, "gapLastAuditId", out var gapLast)
           && TryGetInt64(root, "gapRowCount", out var gapRowCount)
           && TryGetInt64(root, "resumeAuditId", out var resumeAuditId)
            ? new GapBounds
            {
                AnchorAuditId = anchorAuditId,
                GapFirstAuditId = gapFirst,
                GapLastAuditId = gapLast,
                GapRowCount = gapRowCount,
                ResumeAuditId = resumeAuditId,
            }
            : null;

    private static string? ParseResumePreviousHash(JsonElement resumePrevious)
        => resumePrevious.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => resumePrevious.GetString(),
            _ => string.Empty,
        };

    private readonly record struct GapBounds
    {
        public required long AnchorAuditId { get; init; }
        public required long GapFirstAuditId { get; init; }
        public required long GapLastAuditId { get; init; }
        public required long GapRowCount { get; init; }
        public required long ResumeAuditId { get; init; }
    }

    private static (bool Valid, string? Value) ReadOptionalNonEmptyString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return (true, null);
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return (false, null);
        }

        var value = element.GetString();
        return string.IsNullOrEmpty(value) ? (false, null) : (true, value);
    }

    private bool IsConsistent()
        => AnchorEntryHash.Length > 0
           && AnchorAuditId < GapFirstAuditId
           && GapFirstAuditId <= GapLastAuditId
           && GapRowCount >= 1
           && GapRowCount <= GapLastAuditId - GapFirstAuditId + 1
           && GapLastAuditId < ResumeAuditId
           && ResumeAuditId < AttestationAuditId
           && IsResumeLinkConsistent();

    private bool IsResumeLinkConsistent()
        => ResumePreviousHash is null
           || string.Equals(ResumePreviousHash, AnchorEntryHash, StringComparison.Ordinal)
           || (GapLastEntryHash is { Length: > 0 }
               && string.Equals(ResumePreviousHash, GapLastEntryHash, StringComparison.Ordinal));

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return value.Length > 0;
    }

    private static bool TryGetInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt64(out value);
    }

    public string ResourceId
        => string.Create(CultureInfo.InvariantCulture, $"gap:{GapFirstAuditId}-{GapLastAuditId}");
}
