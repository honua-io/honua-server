// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Tiles;

namespace Honua.Core.Tests.Features.Tiles;

public sealed class TileMatrixSetRegistryWave4Tests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, 100_000_000)]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, int.MaxValue)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, 100_000_000)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, int.MaxValue)]
    public void TryGetGeometry_BuiltInExcessiveMaxLevel_ClampsToMaxSupportedZoomLevel(
        string tileMatrixSetId,
        int requestedMaxLevel)
    {
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions());

        registry.TryGetGeometry(tileMatrixSetId, TileMath.MaxSupportedZoomLevel, out var baseline).Should().BeTrue();
        registry.TryGetGeometry(tileMatrixSetId, requestedMaxLevel, out var clamped).Should().BeTrue();

        clamped.Should().NotBeNull();
        clamped!.Levels.Should().HaveCount(TileMath.MaxSupportedZoomLevel + 1);
        clamped.Levels[^1].Level.Should().Be(TileMath.MaxSupportedZoomLevel);
        clamped.Levels[^1].MatrixWidth.Should().BePositive();
        clamped.Levels[^1].MatrixHeight.Should().BePositive();
        clamped.Should().BeSameAs(baseline, "excessive zoom requests must reuse the clamped built-in cache entry");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, -1)]
    [InlineData(TileMatrixSetRegistry.WebMercatorQuadId, int.MinValue)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, -1)]
    [InlineData(TileMatrixSetRegistry.WorldCrs84QuadId, int.MinValue)]
    public void TryGetGeometry_BuiltInNegativeMaxLevel_ClampsToZero(
        string tileMatrixSetId,
        int requestedMaxLevel)
    {
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions());

        registry.TryGetGeometry(tileMatrixSetId, 0, out var baseline).Should().BeTrue();
        registry.TryGetGeometry(tileMatrixSetId, requestedMaxLevel, out var clamped).Should().BeTrue();

        clamped.Should().NotBeNull();
        clamped!.Levels.Should().ContainSingle();
        clamped.Levels[0].Level.Should().Be(0);
        clamped.Should().BeSameAs(baseline);
    }
}
