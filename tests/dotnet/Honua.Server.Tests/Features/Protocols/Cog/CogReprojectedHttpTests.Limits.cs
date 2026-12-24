// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using SkiaSharp;
using static Honua.Server.Tests.Features.Protocols.Cog.CogObjectStoreEmulator;

namespace Honua.Server.Tests.Features.Protocols.Cog;

public sealed partial class CogReprojectedHttpTests
{
    // protects=nodata pixels are transparent and never tint their neighbours; fails_when=a pixel is hidden on valid
    // ground, drawn on nodata or blended; no_claim=pixels within a tenth of a source pixel of a square's edge.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_CheckerboardNoData_HidesExactlyTheNoDataPixels()
    {
        const int level = 14;
        const double center = 256 * ReprojectedCogFixtures.PixelSize;
        await RegisterAsync(OtherLayer, ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.Checkerboard));
        var (row, col) = TileAtSourceOffset(level, center);

        using var response = await _fixture.Client.GetAsync($"/rest/services/{OtherLayer}/ImageServer/tile/{level}/{row}/{col}?format=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        var bounds = TileMath.GetTileBounds((int)col, (int)row, level);
        var step = (bounds.XMax - bounds.XMin) / bitmap.Width;
        var compared = 0;
        for (var i = 0; i < bitmap.Width * bitmap.Height; i++)
        {
            var (x, y) = (i % bitmap.Width, i / bitmap.Width);
            var ground = Utm33TransformService.Transform((bounds.XMin + ((x + 0.5) * step), bounds.YMax - ((y + 0.5) * step)), (3857, 32633));
            var column = (ground.X - ReprojectedCogFixtures.OriginEasting) / ReprojectedCogFixtures.PixelSize;
            var line = (ReprojectedCogFixtures.OriginNorthing - ground.Y) / ReprojectedCogFixtures.PixelSize;
            if (column is < 1 or > 511 || line is < 1 or > 511 || DistanceToEdge(column) < 0.1 || DistanceToEdge(line) < 0.1)
            {
                continue;
            }

            var pixel = bitmap.GetPixel(x, y);
            var isValid = (((int)line / 4) + ((int)column / 4)) % 2 == 0;
            (pixel.Alpha, pixel.Red).Should().Be(isValid ? ((byte)255, (byte)200) : ((byte)0, pixel.Red));
            compared++;
        }

        compared.Should().BeGreaterThan(10_000);
    }

    // protects=a tile across four stored tiles costs few requests to storage; fails_when=it needs more than two range
    // reads; no_claim=files whose tiles are not stored in row order.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_AcrossFourStoredTiles_IssuesAtMostTwoRangeReads()
    {
        const double corner = 4 * 256 * ReprojectedCogFixtures.PixelSize;
        await RegisterAsync(OtherLayer, ReprojectedCogFixtures.PathOf(ReprojectedCogFixtures.NoOverviews));
        var (row, col) = TileAtSourceOffset(15, corner);
        using var warm = await _fixture.Client.GetAsync($"/rest/services/{OtherLayer}/ImageServer/tile/15/{row}/{col}?format=png");
        warm.StatusCode.Should().Be(HttpStatusCode.OK);
        _recorder.Reset();

        using var response = await _fixture.Client.GetAsync($"/rest/services/{OtherLayer}/ImageServer/tile/15/{row}/{col}?format=png");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _recorder.Reads.Should().HaveCountGreaterThan(0).And.HaveCountLessThanOrEqualTo(2);
    }

    // protects=repeated tiles put no load on the database; fails_when=the second request transforms coordinates again;
    // no_claim=reuse across server processes.
    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_SecondRequestForSameTile_MakesNoTransformCalls()
    {
        var (row, col) = CenterTile(TileMatrixSetRegistry.WebMercatorQuadId, 13);
        var url = $"/rest/services/{UtmLayer}/ImageServer/tile/13/{row}/{col}?format=";
        var before = _transformCalls.Calls;
        using var first = await _fixture.Client.GetAsync(url + "png");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterFirst = _transformCalls.Calls;
        _recorder.Reset();

        using var second = await _fixture.Client.GetAsync(url + "tiff");

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        _recorder.Reads.Should().NotBeEmpty("the second tile is rendered, not replayed from a response cache");
        afterFirst.Should().BeGreaterThan(before);
        _transformCalls.Calls.Should().Be(afterFirst);
    }

    private static double DistanceToEdge(double position)
        => Math.Abs(position - (4 * Math.Round(position / 4)));

    private static (long Row, long Col) TileAtSourceOffset(int level, double offset)
    {
        const double limit = 20_037_508.342789244;
        var (x, y) = Utm33TransformService.Transform(
            (ReprojectedCogFixtures.OriginEasting + offset, ReprojectedCogFixtures.OriginNorthing - offset), (32633, 3857));
        var span = 2 * limit / (1 << level);
        return ((long)((limit - y) / span), (long)((x + limit) / span));
    }
}
