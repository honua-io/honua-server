// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Honua.Routing.Features.Routing.Domain;

public static class AdvertisedTravelMode
{
    // The profile id is a stable 16-character value because clients persist it in saved layers.
    public static string CreateId(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("honua-travel-mode:" + name.ToLowerInvariant()));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        var id = new char[16];
        for (var i = 0; i < id.Length; i++)
        {
            id[i] = alphabet[hash[i] % alphabet.Length];
        }

        return new string(id);
    }

    // Clients name a mode by its provider name, its advertised id or its one-based position. An unknown value is returned
    // unchanged, so the request validation names it.
    public static string? Resolve(
        string? requestedMode,
        RoutingProviderCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        if (string.IsNullOrWhiteSpace(requestedMode))
        {
            return requestedMode;
        }

        var trimmed = requestedMode.Trim();
        var modes = capabilities.SupportedTravelModes;
        for (var i = 0; i < modes.Count; i++)
        {
            if (string.Equals(modes[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return modes[i];
            }
        }

        for (var i = 0; i < modes.Count; i++)
        {
            var mode = modes[i];
            if (string.Equals(CreateId(mode), trimmed, StringComparison.Ordinal) ||
                string.Equals((i + 1).ToString(CultureInfo.InvariantCulture), trimmed, StringComparison.Ordinal))
            {
                return mode;
            }
        }

        return trimmed;
    }
}
