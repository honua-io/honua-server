// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Db.Postgres.Features.Observability;

internal static class OpsAutonomyAuditDetails
{
    internal static string BuildPolicy(
        OpsAutonomyPolicy? previous,
        OpsAutonomyPolicy current,
        string? reason)
    {
        return WriteAuditDetails(new AuditDetailsPayload
        {
            SubjectProperty = "rule",
            SubjectValue = current.Rule,
            Previous = previous is null ? null : SerializePolicySnapshot(previous),
            Current = SerializePolicySnapshot(current),
            Reason = reason,
        });
    }

    internal static string BuildSettings(SettingsAuditInput input)
    {
        return WriteAuditDetails(new AuditDetailsPayload
        {
            SubjectProperty = "settingsId",
            SubjectValue = input.SettingsId,
            Previous = input.Previous is null ? null : SerializeSettingsSnapshot(input.Previous),
            Current = SerializeSettingsSnapshot(input.Current),
            Reason = input.Reason,
        });
    }

    private static string WriteAuditDetails(AuditDetailsPayload payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(payload.SubjectProperty, payload.SubjectValue);
            WriteOptionalSnapshot(writer, "previous", payload.Previous);
            writer.WritePropertyName("current");
            writer.WriteRawValue(payload.Current, skipInputValidation: true);
            WriteOptionalDigest(writer, "previousPolicyDigest", payload.Previous);
            writer.WriteString("newPolicyDigest", ComputeSha256Hex(payload.Current));
            if (!string.IsNullOrWhiteSpace(payload.Reason))
            {
                writer.WriteString("reason", payload.Reason);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteOptionalSnapshot(Utf8JsonWriter writer, string propertyName, byte[]? snapshot)
    {
        if (snapshot is null)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WritePropertyName(propertyName);
        writer.WriteRawValue(snapshot, skipInputValidation: true);
    }

    private static void WriteOptionalDigest(Utf8JsonWriter writer, string propertyName, byte[]? snapshot)
    {
        if (snapshot is null)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WriteString(propertyName, ComputeSha256Hex(snapshot));
    }

    private static byte[] SerializePolicySnapshot(OpsAutonomyPolicy policy)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("rule", policy.Rule);
            writer.WriteString("mode", policy.Mode.ToString());
            writer.WriteNumber("maxAutoActionsPerWindow", policy.MaxAutoActionsPerWindow);
            writer.WriteNumber("windowSeconds", (int)Math.Ceiling(policy.Window.TotalSeconds));
            writer.WriteNumber("maxBlastRadius", policy.MaxBlastRadius);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] SerializeSettingsSnapshot(OpsAutonomySettings settings)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("killSwitchEnabled", settings.KillSwitchEnabled);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> value)
        => Convert.ToHexStringLower(SHA256.HashData(value));

    internal readonly record struct SettingsAuditInput
    {
        public required string SettingsId { get; init; }
        public required OpsAutonomySettings? Previous { get; init; }
        public required OpsAutonomySettings Current { get; init; }
        public required string? Reason { get; init; }
    }

    private readonly record struct AuditDetailsPayload
    {
        public required string SubjectProperty { get; init; }
        public required string SubjectValue { get; init; }
        public required byte[]? Previous { get; init; }
        public required byte[] Current { get; init; }
        public required string? Reason { get; init; }
    }
}
