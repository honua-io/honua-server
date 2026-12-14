// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Infrastructure.Rendering;

// A layer's own style is addressed by the layer's catalog id. A layer name is unique only within
// one service, so two services publishing same-named layers would otherwise share one style id
// and an edit through either link would reach only one of the layers.
internal static class LayerStyleIds
{
    public static string Of(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Metadata.Id;
    }

    public static MetadataV2Object? Resolve(MetadataV2GraphSnapshot snapshot, string styleId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Index.ResourcesById.TryGetValue(styleId, out var resource)
            && resource.Type != MetadataV2ObjectType.Style
                ? resource
                : null;
    }
}
