// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.SharedCaching;

// Every path ends in a wildcard so that all query-string variants of an address are invalidated with it. CloudFront allows
// only 15 wildcard paths in progress at once across the distribution, so an edit names a small, fixed set.
internal static class CdnPaths
{
    internal static readonly string[] Everything = ["/*"];

    internal static readonly string[] EveryOgcSurface = ["/ogc/*"];

    // STAC collection extents are computed from a layer's features, so every edit reaches them.
    internal const string EveryStacSurface = "/stac/*";

    // Routes match without regard to case and the CDN keys with regard to it; the lower-case spelling and the one given cover what clients are handed.
    internal static string[] ForEditedLayer(int layerId, IEnumerable<string> serviceIds) =>
    [
        $"/tiles/{layerId}/*",
        .. EveryOgcSurface,
        EveryStacSurface,
        .. serviceIds
            .SelectMany(serviceId => new[] { serviceId, serviceId.ToLowerInvariant() })
            .Distinct(StringComparer.Ordinal)
            .Select(serviceId => $"/rest/services/{Uri.EscapeDataString(serviceId)}/*"),
    ];

    // A service path is already escaped and may carry a folder segment, e.g. /rest/services/{folder}/{publicName}.
    internal static IEnumerable<string> ForServicePaths(IEnumerable<string> servicePaths) =>
        servicePaths
            .SelectMany(servicePath => new[] { servicePath, servicePath.ToLowerInvariant() })
            .Distinct(StringComparer.Ordinal)
            .Select(servicePath => $"{servicePath}/*");
}
