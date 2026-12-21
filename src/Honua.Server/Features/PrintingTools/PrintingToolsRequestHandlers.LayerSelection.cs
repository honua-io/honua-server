// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.MapServer;

namespace Honua.Server.Features.PrintingTools;

internal static partial class PrintingToolsRequestHandlers
{
    // A service-level layer prints its default-visible sublayers in the order MapServer export paints them.
    private static MetadataV2Layer[] ServiceSublayersBottomFirst(
        MetadataV2GraphSnapshot snapshot,
        string serviceId)
    {
        var shown = snapshot.Index.PublicationsByService[serviceId]
            .Where(publication => ResolveResource(snapshot, publication)?.Display?.DefaultVisibility ?? true)
            .OrderBy(publication => publication.LayerIndex ?? int.MaxValue)
            .ToArray();
        return MapServerPaintOrder.BottomFirst(shown);
    }
}
