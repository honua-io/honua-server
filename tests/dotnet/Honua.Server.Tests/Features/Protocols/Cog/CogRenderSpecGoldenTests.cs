// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogRenderSpecGoldenTests : IDisposable
{
    private const string FourBandFixture = "render_4band_uint16.tif";
    private const int TileZ = 12;
    private const int TileX = 2048;
    private const int TileY = 2048;

    private readonly CogControlGridCache _grids = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose()
    {
        _grids.Dispose();
        _cache.Dispose();
    }

    // protects=Honua expression/rescale/colormap tile rendering matches checked-in TiTiler 2.5.0 golden PNGs within 1 DN mean and 4 DN max; fails_when=expression
    // evaluation, rescale, colormap lookup, or nodata masking drifts from TiTiler; no_claim=reprojection accuracy covered by CogReprojectionAccuracyTests.
    [UnitTheory]
    [InlineData("render_ndvi_rdylgn.png", "?expression=(b4-b3)/(b4%2Bb3)&rescale=-1,1&colormapName=rdylgn")]
    [InlineData("render_viridis.png", "?bidx=1&rescale=0,10000&colormap_name=viridis")]
    [InlineData("render_terrain.png", "?bands=2&rescale=0,10000&colormapName=terrain")]
    public async Task HandleTileAsync_FourBandFixture_MatchesTiTilerGoldenWithinTolerance(
        string goldenFile,
        string queryString)
    {
        var (status, bytes, _) = await ExecuteTileAsync(FourBandFixture, queryString);
        status.Should().Be(StatusCodes.Status200OK);

        using var actual = SKBitmap.Decode(bytes);
        using var expected = SKBitmap.Decode(await File.ReadAllBytesAsync(ReprojectedCogFixtures.PathOf(goldenFile)));
        var diff = CompareBitmaps(actual, expected, goldenFile);

        diff.TransparentCount.Should().Be(16 * 16);
        diff.VisibleCount.Should().Be((256 * 256) - (16 * 16));
        diff.MeanAbsDiff.Should().BeLessThanOrEqualTo(1.0);
        diff.MaxAbsDiff.Should().BeLessThanOrEqualTo(4);
    }

    // protects=canonical/TiTiler aliases and infix/JSON expressions produce identical ETags and byte-identical PNGs; fails_when=alias
    // or JSON lowering alters the canonical hash or rendered bytes; no_claim=invalid alias conflicts.
    [UnitTheory]
    [InlineData("?bands=3,2,1&rescale=0,10000", "?bidx=3&bidx=2&bidx=1&rescale=0,10000")]
    [InlineData(
        "?expression=(b4-b3)/(b4%2Bb3)&rescale=-1,1&colormapName=rdylgn",
        "?expressionJson=[\"/\",[\"-\",[\"band\",4],[\"band\",3]],[\"%2B\",[\"band\",4],[\"band\",3]]]&rescale=-1,1&colormap_name=rdylgn")]
    public async Task HandleTileAsync_EquivalentQueries_ProduceByteIdenticalPngAndSameETag(
        string firstQuery,
        string secondQuery)
    {
        var first = await ExecuteTileAsync(FourBandFixture, firstQuery);
        var second = await ExecuteTileAsync(FourBandFixture, secondQuery);

        first.StatusCode.Should().Be(StatusCodes.Status200OK);
        second.StatusCode.Should().Be(StatusCodes.Status200OK);
        first.ETag.Should().NotBeNullOrWhiteSpace().And.Be(second.ETag);
        first.Body.Should().Equal(second.Body);
    }

    // protects=division-by-zero pixels render transparent alpha 0 instead of an Inf/NaN color; fails_when=zero-denominator
    // expressions evaluate to a visible colormap color; no_claim=TiTiler's unmasked 0/0 behavior.
    [UnitTest]
    public void HandleTileAsync_DivisionByZeroExpression_MasksZeroDenominatorPixelsTransparent()
    {
        var metadata = CreateFourBandUint16Metadata();
        ushort[] raw = [10, 20, 0, 0, 10, 20, 100, 300, 10, 20, 300, 100, 10, 20, 0, 0];
        var samples = new byte[raw.Length * 2];
        for (var i = 0; i < raw.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(i * 2, 2), raw[i]);
        }

        var spec = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["expression"] = ["(b4-b3)/(b4+b3)"],
            ["rescale"] = ["-1,1"],
            ["colormapName"] = ["rdylgn"],
        }).Spec!;

        var block = CogRenderedTileEncoder.ToBlock(samples, metadata, spec)!;
        var encoded = CogRenderedTileEncoder.Encode(block, metadata, (spec, CogTileOutputFormat.Png))!.Value.Data;

        using var bitmap = SKBitmap.Decode(encoded);
        bitmap.GetPixel(0, 0).Alpha.Should().Be(0);
        bitmap.GetPixel(1, 0).Alpha.Should().Be(255);
        bitmap.GetPixel(0, 1).Alpha.Should().Be(255);
        bitmap.GetPixel(1, 1).Alpha.Should().Be(0);
    }

    // protects=structured 400 responses include code, parameters, and position/jsonPointer; fails_when=a refused request
    // drops its error code, offending parameter list, or expression location; no_claim=GeoServices ImageServer envelopes.
    [UnitTheory]
    [InlineData("?bands=1&bidx=2", "conflicting_parameter", "bands,bidx|")]
    [InlineData("?color_formula=gamma%20rgb%203.5", "unsupported_parameter", "color_formula|")]
    [InlineData("?bands=1&colormapName=viridis", "rescale_required", "rescale|")]
    [InlineData("?expression=b1;b2;b3;b4;b1", "expression_invalid", "expression|pos")]
    [InlineData("?expressionJson=[[\"band\",1],[\"band\",2],[\"band\",3],[\"band\",4],[\"band\",1]]", "expression_invalid", "expressionJson|/4")]
    public async Task HandleTileAsync_RefusedRenderRequest_ReturnsStructuredCodeParametersAndLocation(
        string queryString,
        string expectedCode,
        string expectedContract)
    {
        var contractParts = expectedContract.Split('|');
        var (status, body, _) = await ExecuteTileAsync(FourBandFixture, queryString);

        status.Should().Be(StatusCodes.Status400BadRequest);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        var parameters = doc.RootElement.GetProperty("parameters").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        parameters.Should().Equal(contractParts[0].Split(','));
        if (contractParts[1] == "pos")
        {
            doc.RootElement.GetProperty("position").GetInt32().Should().BeGreaterThanOrEqualTo(0);
        }
        else if (contractParts[1].Length > 0)
        {
            doc.RootElement.GetProperty("jsonPointer").GetString().Should().Be(contractParts[1]);
        }
    }

    // protects=different colormaps produce distinct ETags and tile bytes; fails_when=distinct colormapName values
    // share an ETag or render identical bytes; no_claim=cloud object cache persistence.
    [UnitTest]
    public async Task HandleTileAsync_DifferentColormaps_VaryETagAndPixels()
    {
        var viridis = await ExecuteTileAsync(FourBandFixture, "?bands=1&rescale=0,10000&colormapName=viridis");
        var terrain = await ExecuteTileAsync(FourBandFixture, "?bands=1&rescale=0,10000&colormapName=terrain");

        viridis.StatusCode.Should().Be(StatusCodes.Status200OK);
        terrain.StatusCode.Should().Be(StatusCodes.Status200OK);
        viridis.ETag.Should().NotBe(terrain.ETag);
        viridis.Body.Should().NotEqual(terrain.Body);
    }

    private static (double MeanAbsDiff, int MaxAbsDiff, int VisibleCount, int TransparentCount) CompareBitmaps(
        SKBitmap actual,
        SKBitmap expected,
        string goldenFile)
    {
        actual.Width.Should().Be(expected.Width);
        actual.Height.Should().Be(expected.Height);
        double sumAbsDiff = 0;
        var maxAbsDiff = 0;
        int visible = 0, transparent = 0;

        for (var y = 0; y < expected.Height; y++)
        {
            for (var x = 0; x < expected.Width; x++)
            {
                var a = actual.GetPixel(x, y);
                var e = expected.GetPixel(x, y);
                a.Alpha.Should().Be(e.Alpha, "alpha mismatch at ({0},{1}) for {2}", x, y, goldenFile);
                if (e.Alpha == 0)
                {
                    transparent++;
                    continue;
                }

                visible++;
                foreach (var diff in new[] { Math.Abs(a.Red - e.Red), Math.Abs(a.Green - e.Green), Math.Abs(a.Blue - e.Blue) })
                {
                    sumAbsDiff += diff;
                    maxAbsDiff = Math.Max(maxAbsDiff, diff);
                }
            }
        }

        return (sumAbsDiff / (visible * 3.0), maxAbsDiff, visible, transparent);
    }

    private static CogMetadata CreateFourBandUint16Metadata() => new(
        Width: 2,
        Height: 2,
        BandCount: 4,
        PixelType: "uint16",
        Srid: 3857,
        Compression: "NONE",
        TileWidth: 2,
        TileHeight: 2,
        OverviewLevels: [],
        Extent: new RasterExtent { XMin = 0, YMin = 0, XMax = 2, YMax = 2, Srid = 3857 })
    {
        BitsPerSample = 16,
        NoData = "65535",
    };

    private async Task<(int StatusCode, byte[] Body, string? ETag)> ExecuteTileAsync(string fixtureFile, string queryString)
    {
        var (registration, reader) = await ReprojectedCogFixtures.OpenAsync(fixtureFile);
        var service = CreateEndpointService(registration, reader);

        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = $"/api/v1/cloud-rasters/{registration.Id}/tiles/WebMercatorQuad/{TileZ}/{TileX}/{TileY}.png";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();

        var result = await service.HandleTileAsync(
            new CogTileRouteInput
            {
                Context = context,
                Id = registration.Id,
                TileMatrixSetId = TileMatrixSetRegistry.WebMercatorQuadId,
                Z = TileZ,
                X = TileX,
                Y = TileY,
                Format = "png",
            },
            CancellationToken.None);
        await result.ExecuteAsync(context);

        return (context.Response.StatusCode, ((MemoryStream)context.Response.Body).ToArray(), context.Response.Headers.ETag.ToString());
    }

    private CogTileEndpointService CreateEndpointService(CogRegistration registration, CountingRangeReader reader)
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(registration.Id, Arg.Any<CancellationToken>()).Returns(registration);

        var (graph, authorizer) = CreateAuthorizedGraph();
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var transformer = new CogControlGridTransformer(new Utm33TransformService(), _grids.Entries);
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [reader],
            MetadataReader = new CogMetadataExtractor(),
            CogStore = store,
            Cache = _cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
            Footprints = transformer,
            WarpedReader = new CogWarpedTileReader([reader], registry, transformer, Options.Create(new RasterDynamicTilingOptions())),
        });

        return new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = store,
            Resolver = resolver,
            GraphProvider = graph,
            LayerAccessAuthorizer = authorizer,
            ProblemWriter = new CogUnsupportedProblemWriter(
                new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(Substitute.For<IExecutionJobDefinitionRegistry>()))),
            TileMatrixSets = registry,
        });
    }

    private static (IMetadataV2GraphProvider Graph, ILayerAccessAuthorizer Authorizer) CreateAuthorizedGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-cog-1", "cog-raster", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-cog-1", "res-cog-1", "rasters:1", storageLayerId: 1)
            .AddService("svc-cog-1", "cog-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("pub-cog-1", "svc-cog-1", "res-cog-1", layerIndex: 1, storageBindingId: "bind-cog-1", publicationType: ReprojectedCogFixtures.ImageLayerType)
            .BuildProvider();

        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<MetadataV2Layer>(), Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());

        return (graph, authorizer);
    }
}
