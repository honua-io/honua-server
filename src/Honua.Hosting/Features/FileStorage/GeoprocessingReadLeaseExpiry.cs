// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.FileStorage;

// Monotonic lease-expiry calculation so a concurrent consumer with a shorter lease never
// truncates a longer active read lease held by another reader.
internal static class GeoprocessingReadLeaseExpiry
{
    public static string MonotonicExpiryTicks(string? existingText, DateTimeOffset requestedExpiry)
    {
        var requestedTicks = requestedExpiry.UtcTicks;
        if (existingText is not null
            && long.TryParse(existingText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var existingTicks)
            && existingTicks > requestedTicks)
        {
            return existingTicks.ToString(CultureInfo.InvariantCulture);
        }

        return requestedTicks.ToString(CultureInfo.InvariantCulture);
    }

    public static async Task<string?> TryReadFileTextAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
