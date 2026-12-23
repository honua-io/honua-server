// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Embedded sprite assets served by the GeoServices VectorTileServer resources surface.
// By design the sprite pipeline is scoped-minimal:
// Honua does not author per-service sprite sheets, so the sprite bytes are deterministic
// in-process stubs.

namespace Honua.Protocols.GeoServices.VectorTileServer.Services;

internal static class VectorTileEmbeddedAssets
{
    internal const string SpriteJsonContentType = "application/json";

    internal const string SpritePngContentType = "image/png";

    internal const string SpriteIndexJson = "{}";

    // 1x1 fully transparent 8-bit RGBA PNG (sig + IHDR + IDAT + IEND).
    private static readonly byte[] TransparentPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0B, 0x49, 0x44, 0x41,
        0x54, 0x78, 0xDA, 0x63, 0x60, 0x00, 0x02, 0x00,
        0x00, 0x05, 0x00, 0x01, 0xE9, 0xFA, 0xDC, 0xD8,
        0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44,
        0xAE, 0x42, 0x60, 0x82,
    ];

    internal static byte[] GetSpritePng() => (byte[])TransparentPngBytes.Clone();
}
