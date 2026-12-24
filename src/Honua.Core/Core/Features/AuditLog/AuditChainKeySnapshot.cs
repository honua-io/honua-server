// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog;

public sealed class AuditChainKeySnapshot
{
    public const string PreviousKeySettingName = "AuditLog:ChainVerification:PreviousKey";

    public AuditChainKeySnapshot(string? configuredKey, string? configuredPreviousKey = null)
    {
        Key = AuditChainKeyMaterial.Decode(configuredKey, AuditChainKeyMaterial.DefaultSettingName);
        RetiredKeys = DecodeRetiredKeys(configuredPreviousKey);
        if (RetiredKeys.Count > 0 && !AuditChainKeyMaterial.IsConfigured(Key))
        {
            throw new InvalidOperationException(
                $"{PreviousKeySettingName} cannot be configured without {AuditChainKeyMaterial.DefaultSettingName}.");
        }
    }

    public ReadOnlyMemory<byte> Key { get; }

    public IReadOnlyList<ReadOnlyMemory<byte>> RetiredKeys { get; }

    // Base64 never contains a comma, so a setting with a single key reads as a list of one.
    private static ReadOnlyMemory<byte>[] DecodeRetiredKeys(string? configured)
        => [.. (configured ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(key => AuditChainKeyMaterial.Decode(key, PreviousKeySettingName))];
}
