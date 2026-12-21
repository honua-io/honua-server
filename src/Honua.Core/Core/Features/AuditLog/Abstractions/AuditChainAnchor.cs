// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Honua.Core.Features.AuditLog.Abstractions;

// A chain head signed under the chain key, so a copy kept outside the database cannot be forged by whoever can
// rewrite the table.
public sealed record AuditChainAnchor
{
    public const string Schema = "honua.audit-chain-anchor/v1";

    public required long Sequence { get; init; }

    public required long AuditId { get; init; }

    public required string EntryHash { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }

    public required string Mac { get; init; }

    public static AuditChainAnchor Sign(ReadOnlySpan<byte> chainKey, AuditChainHead head, DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(head);
        var unsigned = new AuditChainAnchor
        {
            Sequence = head.Sequence,
            AuditId = head.AuditId,
            EntryHash = head.EntryHash,
            RecordedAt = recordedAt,
            Mac = string.Empty,
        };
        return unsigned with { Mac = unsigned.ComputeMac(chainKey) };
    }

    // A head may replace the stored one only when it is at least as far along the chain.
    public bool IsBehind(AuditChainAnchor stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return Sequence < stored.Sequence || AuditId < stored.AuditId;
    }

    public bool Verifies(ReadOnlySpan<byte> chainKey)
    {
        if (chainKey.Length < AuditChainKeyMaterial.MinimumLength || Mac.Length == 0)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(ComputeMac(chainKey)),
            Encoding.ASCII.GetBytes(Mac));
    }

    public byte[] ToJsonUtf8()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            writer.WriteNumber("sequence", Sequence);
            writer.WriteNumber("auditId", AuditId);
            writer.WriteString("entryHash", EntryHash);
            writer.WriteString("recordedAt", RecordedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("mac", Mac);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    // Null when the document is not an anchor of this schema; the caller treats that as a tampered anchor.
    public static AuditChainAnchor? TryParse(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !AuditChainJson.TryGetString(root, "schema", out var schema)
                || !string.Equals(schema, Schema, StringComparison.Ordinal)
                || !AuditChainJson.TryGetInt64(root, "sequence", out var sequence)
                || !AuditChainJson.TryGetInt64(root, "auditId", out var auditId)
                || !AuditChainJson.TryGetString(root, "entryHash", out var entryHash)
                || !AuditChainJson.TryGetString(root, "recordedAt", out var recordedAtText)
                || !DateTimeOffset.TryParse(recordedAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var recordedAt)
                || !AuditChainJson.TryGetString(root, "mac", out var mac)
                || sequence < 1)
            {
                return null;
            }

            return new AuditChainAnchor
            {
                Sequence = sequence,
                AuditId = auditId,
                EntryHash = entryHash,
                RecordedAt = recordedAt,
                Mac = mac,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string ComputeMac(ReadOnlySpan<byte> chainKey)
    {
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{Schema}|{Sequence}|{AuditId}|{EntryHash.Length}:{EntryHash}|{RecordedAt.UtcTicks}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(chainKey, Encoding.UTF8.GetBytes(canonical)));
    }
}
