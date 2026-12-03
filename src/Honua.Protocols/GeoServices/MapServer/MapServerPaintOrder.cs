// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.MapServer;

// A map service lists its layers top first: layer 0, or the first dynamicLayers entry, is drawn on top
// and is the layer identify probes first. Painting therefore runs from the end of that list.
internal static class MapServerPaintOrder
{
    internal static T[] BottomFirst<T>(IReadOnlyList<T> topFirstLayers) => [.. Enumerable.Reverse(topFirstLayers)];
}
