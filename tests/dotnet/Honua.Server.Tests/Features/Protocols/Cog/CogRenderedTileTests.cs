// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogRenderedTileTests : IDisposable
{
    private const string Fixture = "cog_roster_z12_deflate";
    private const string Viridis = "viridis";

    private readonly CogControlGridCache _grids = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _grids.Dispose();
        _cache.Dispose();
    }

    // protects=a tile stored on the map grid is coloured from its own samples; fails_when=the colour table, overzoom or
    // nodata transparency is wrong; no_claim=files that have to be reprojected.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_ColormapOnStoredTile_ColoursEachSample()
    {
        var samples = await ReadFixtureAsync($"{Fixture}_z13.bin");
        var table = RasterColormapCatalog.Find(Viridis)!.Value;

        using var bitmap = await RenderAsync(new RasterRenderSpec { IsDefault = false, ColormapName = Viridis });

        var expected = samples.Select(sample => sample == 0
            ? SKColors.Empty
            : new SKColor(table.Span[sample * 4], table.Span[(sample * 4) + 1], table.Span[(sample * 4) + 2]));
        bitmap.Pixels.Should().Equal(expected);
    }

    // protects=the resampling parameter is honoured where a stored tile is enlarged; fails_when=bilinear returns the blocks
    // of a nearest read; no_claim=the interpolation kernel, which the reprojection tests cover.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_BilinearOnEnlargedTile_BlendsNeighbouringSamples()
    {
        using var nearest = await RenderAsync(new RasterRenderSpec { IsDefault = false, Bands = [1] });
        using var bilinear = await RenderAsync(new RasterRenderSpec { IsDefault = false, Resampling = RasterResampling.Bilinear });

        var differences = nearest.Pixels.Zip(bilinear.Pixels, static (left, right) => Math.Abs(left.Red - right.Red)).ToArray();
        differences.Should().Contain(static difference => difference > 0);
        differences.Average().Should().BeLessThan(2);
    }

    // protects=a colour given for every stored value colours every blended pixel; fails_when=the fraction of a blend misses its
    // whole number and leaves a hole; no_claim=files that store fractions.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_ColourPerValueOnBlendedTile_LeavesNoHoles()
    {
        var greys = Enumerable.Range(0, 256).ToDictionary(static value => $"{value}", static value => new[] { value, value, value });
        var bound = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["colormap"] = [JsonSerializer.Serialize(greys)],
            ["resampling"] = ["bilinear"],
        });

        using var coloured = await RenderAsync(bound.Spec!);

        using var plain = await RenderAsync(new RasterRenderSpec { IsDefault = false, Resampling = RasterResampling.Bilinear });
        coloured.Pixels.Should().Equal(plain.Pixels);
    }

    // protects=a blended value that happens to equal the nodata code is still data; fails_when=the code is compared after
    // resampling; no_claim=samples that hold the code themselves.
    [UnitTest]
    public async Task ResolveStandaloneTileAsync_BlendEqualToNoDataCode_StaysVisible()
    {
        var samples = await ReadFixtureAsync($"{Fixture}_z13.bin");
        var absentCodes = Enumerable.Range(samples.Min(), samples.Max() - samples.Min()).Where(code => !samples.Contains((byte)code));

        foreach (var code in absentCodes)
        {
            using var bitmap = await RenderAsync(new RasterRenderSpec { IsDefault = false, Resampling = RasterResampling.Bilinear, NoData = code });

            bitmap.Pixels.Should().OnlyContain(static pixel => pixel.Alpha == byte.MaxValue, "no sample holds {0}", code);
        }
    }

    private async Task<SKBitmap> RenderAsync(RasterRenderSpec spec)
    {
        var reader = new CountingRangeReader(await ReadFixtureAsync(Fixture + ".tif"));
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var transformer = new CogControlGridTransformer(new Utm33TransformService(), _grids.Entries);
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [reader],
            MetadataReader = new CogMetadataExtractor(),
            CogStore = Substitute.For<ICogStore>(),
            Cache = _cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
            Footprints = transformer,
            WarpedReader = new CogWarpedTileReader([reader], registry, transformer, Options.Create(new RasterDynamicTilingOptions())),
        });

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = new CogRegistration
            {
                Id = 1,
                LayerId = 1,
                Name = Fixture,
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                ObjectKey = Fixture,
                CreatedAt = DateTimeOffset.UnixEpoch,
            },
            Tile = new TileIndex(13, 1310, 3166),
            OutputFormat = CogTileOutputFormat.Png,
            RenderSpec = spec,
        });

        return SKBitmap.Decode(outcome.Tile!.Value.Data);
    }

    private static Task<byte[]> ReadFixtureAsync(string name)
        => File.ReadAllBytesAsync(Path.Join(AppContext.BaseDirectory, "CogFixtures", name));
}
