// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Infrastructure.Caching;

// Every vector tile route and the seed and warm jobs address a cached tile by the layer it was drawn
// from. The bytes depend only on that layer and the key's options, so a route-specific name would keep
// a seeded tile from ever being served. Storage layer ids can repeat across connections; the resource
// and storage binding ids keep those layers apart.
internal static class MvtTileCacheAddress
{
    internal const string ServiceKey = "layers";

    // Metadata ids may contain the separator, so the resource id is preceded by its length.
    internal static string LayerKey(int storageLayerId, string? resourceId, string? storageBindingId)
        => string.Create(CultureInfo.InvariantCulture, $"{storageLayerId}:{resourceId?.Length}:{resourceId}:{storageBindingId}");
}
