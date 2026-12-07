// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Hosting.KeyRingReset;

internal enum KeyRingResetRequest
{
    NotRequested = 0,

    Requested = 1,

    Invalid = 2,
}

internal static class KeyRingResetMode
{
    internal const string SwitchKey = "HONUA_RESET_KEY_RING";

    internal const string ConfirmKey = "HONUA_RESET_KEY_RING_CONFIRM";

    internal const string ExpectedConfirmation = "RESET-OPERATION-KEY-RING";

    internal const string ActorKey = "HONUA_RESET_KEY_RING_ACTOR";

    internal const string ReasonKey = "HONUA_RESET_KEY_RING_REASON";

    internal const string DefaultActor = "operator";

    internal static KeyRingResetRequest Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var raw = configuration[SwitchKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return KeyRingResetRequest.NotRequested;
        }

        return raw.Trim() switch
        {
            var value when bool.TryParse(value, out var enabled) =>
                enabled ? KeyRingResetRequest.Requested : KeyRingResetRequest.NotRequested,
            "1" => KeyRingResetRequest.Requested,
            "0" => KeyRingResetRequest.NotRequested,
            _ => KeyRingResetRequest.Invalid,
        };
    }

    internal static bool IsConfirmed(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var value = configuration[ConfirmKey]?.Trim();
        return string.Equals(value, ExpectedConfirmation, StringComparison.Ordinal);
    }

    internal static string ResolveActor(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[ActorKey]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return DefaultActor;
        }

        return raw.Length <= 128 ? raw : raw[..128];
    }

    internal static string? ResolveReason(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[ReasonKey]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        return raw.Length <= 512 ? raw : raw[..512];
    }
}
