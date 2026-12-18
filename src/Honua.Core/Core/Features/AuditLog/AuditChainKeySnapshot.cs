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
        PreviousKey = AuditChainKeyMaterial.Decode(configuredPreviousKey, PreviousKeySettingName);
        if (AuditChainKeyMaterial.IsConfigured(PreviousKey) && !AuditChainKeyMaterial.IsConfigured(Key))
        {
            throw new InvalidOperationException(
                $"{PreviousKeySettingName} cannot be configured without {AuditChainKeyMaterial.DefaultSettingName}.");
        }
    }

    public ReadOnlyMemory<byte> Key { get; }

    public ReadOnlyMemory<byte> PreviousKey { get; }
}
