// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Infrastructure.SharedCaching;

// Bounded, rate-limited post-purge hot-tile warming configuration.
internal sealed class SharedCacheWarmingOptions
{
    internal const int DefaultMaxTrackedTiles = 2048;
    internal const int DefaultMaxTilesPerWarm = 100;
    internal const int DefaultMaxRequestsPerSecond = 20;
    internal const int DefaultMaxConcurrency = 4;
    internal const int DefaultWindowMinutes = 60;
    internal const int DefaultCooldownSeconds = 30;

    // Off by default so automatic warming after purges only runs when operators opt in.
    public bool Enabled { get; set; }

    // Absolute http(s) origin or CDN base URL targeted by warm requests (never derived from untrusted Host headers).
    public string? WarmBaseUrl { get; set; }

    public int MaxTrackedTiles { get; set; } = DefaultMaxTrackedTiles;

    public int MaxTilesPerWarm { get; set; } = DefaultMaxTilesPerWarm;

    public int MaxRequestsPerSecond { get; set; } = DefaultMaxRequestsPerSecond;

    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    public int WindowMinutes { get; set; } = DefaultWindowMinutes;

    public int CooldownSeconds { get; set; } = DefaultCooldownSeconds;

    internal int EffectiveMaxTrackedTiles => Math.Clamp(MaxTrackedTiles, 1, 16_384);

    internal int EffectiveMaxTilesPerWarm => Math.Clamp(MaxTilesPerWarm, 1, 1_000);

    internal int EffectiveMaxRequestsPerSecond => Math.Clamp(MaxRequestsPerSecond, 1, 500);

    internal int EffectiveMaxConcurrency => Math.Clamp(MaxConcurrency, 1, 16);

    internal TimeSpan EffectiveWindow => TimeSpan.FromMinutes(Math.Clamp(WindowMinutes, 1, 1_440));

    internal TimeSpan EffectiveCooldown => TimeSpan.FromSeconds(Math.Clamp(CooldownSeconds, 0, 3_600));

    internal Uri? ResolveBaseUri()
    {
        if (string.IsNullOrWhiteSpace(WarmBaseUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(WarmBaseUrl.Trim(), UriKind.Absolute, out var parsed))
        {
            return null;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment))
        {
            return null;
        }

        if (parsed.IsLoopback || OutboundHttpUrlValidator.IsLocalhostHostName(parsed.Host))
        {
            return null;
        }

        if (IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var literalAddress)
            && OutboundHttpUrlValidator.IsPrivateOrReservedAddress(literalAddress))
        {
            return null;
        }

        return parsed;
    }
}
