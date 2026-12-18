// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

public static class AuditChainKeyMaterial
{
    public const string DefaultSettingName = "AuditLog:ChainVerification:Key";

    public const int MinimumLength = 32;

    public static bool IsConfigured(ReadOnlyMemory<byte> key) => key.Length >= MinimumLength;

    public static bool IsConfigured(ReadOnlySpan<byte> key) => key.Length >= MinimumLength;

    public static ReadOnlyMemory<byte> Decode(string? configured, string settingName = DefaultSettingName)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(configured.Trim());
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                $"{settingName} must be a base64 value.",
                exception);
        }

        if (bytes.Length < MinimumLength)
        {
            throw new InvalidOperationException(
                $"{settingName} must decode to at least {MinimumLength} bytes.");
        }

        return bytes;
    }
}
