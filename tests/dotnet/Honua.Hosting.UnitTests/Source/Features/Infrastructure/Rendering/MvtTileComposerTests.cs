// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Hosting.UnitTests.Features.Infrastructure.Rendering;

public sealed class MvtTileComposerTests
{
    [UnitTest]
    public void Compose_TwoSingleLayerTiles_RenamesEachLayerAndKeepsItsContent()
    {
        // Each source layer: name "layer", one feature payload (field 2) and version 2 (field 15).
        byte[] first = Tile(Layer("layer", feature: [0x08, 0x01]));
        byte[] second = Tile(Layer("layer", feature: [0x08, 0x02]));

        var composed = MvtTileComposer.Compose(
        [
            new NamedMvtTile("roads", first),
            new NamedMvtTile("parcels", second),
        ]);

        composed.Should().Equal(Tile(Layer("roads", feature: [0x08, 0x01])).Concat(Tile(Layer("parcels", feature: [0x08, 0x02]))));
    }

    [UnitTest]
    public void Compose_TruncatedTile_Throws()
    {
        var act = () => MvtTileComposer.Compose([new NamedMvtTile("roads", [0x1A, 0x10, 0x0A])]);

        act.Should().Throw<InvalidDataException>();
    }

    // The composer writes the name first, then the layer's other fields in their original order.
    private static byte[] Layer(string name, byte[] feature)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        return [0x0A, (byte)nameBytes.Length, .. nameBytes, 0x12, (byte)feature.Length, .. feature, 0x78, 0x02];
    }

    private static byte[] Tile(byte[] layer) => [0x1A, (byte)layer.Length, .. layer];
}
