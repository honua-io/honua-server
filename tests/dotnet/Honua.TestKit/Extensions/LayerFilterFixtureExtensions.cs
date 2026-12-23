// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.TestKit.Extensions;

public static class LayerFilterFixtureExtensions
{
    private const string OnlyTheFirstRow = "objectid = 1";
    private const int SiblingLayerIndex = 41;

    public static void HideRowsThroughASiblingLayer(this WebAppFixture fixture)
        => fixture.MutateV2Graph(static graph =>
        {
            var published = graph.Publications.First(IsTestLayer);
            var sibling = published with
            {
                Metadata = published.Metadata with { Id = "sibling-layer", Name = "sibling-layer" },
                LayerIndex = SiblingLayerIndex,
                PermanentFilter = new MetadataV2PermanentFilter { Expression = OnlyTheFirstRow },
            };
            return graph with { Publications = [.. graph.Publications, sibling] };
        });

    public static void HideRowsThroughTheTestLayer(this WebAppFixture fixture)
        => fixture.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Select(static layer => IsTestLayer(layer)
                ? layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = OnlyTheFirstRow } }
                : layer)],
        });

    public static void HideRowsThroughTheResource(this WebAppFixture fixture)
        => fixture.MutateV2Graph(static graph =>
        {
            var published = graph.Publications.First(IsTestLayer);
            return graph with
            {
                Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == published.ResourceId
                    ? resource with { PermanentFilter = new MetadataV2PermanentFilter { Expression = OnlyTheFirstRow } }
                    : resource)],
            };
        });

    private static bool IsTestLayer(MetadataV2Layer layer) => layer.LayerIndex == WebAppFixture.TestLayerId;
}
