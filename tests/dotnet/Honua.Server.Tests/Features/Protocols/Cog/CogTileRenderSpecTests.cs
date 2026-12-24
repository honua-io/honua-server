// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using SkiaSharp;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogTileRenderSpecTests
{
    [UnitTest]
    public void BindQuery_ValidExpressionAndRescale_IgnoresNonRenderAsyncFlag()
    {
        var query = BuildQuery(new Dictionary<string, StringValues>
        {
            ["async"] = "true",
            ["expression"] = "(b1-b2)/(b1+b2)",
            ["rescale"] = "-1,1",
        });

        var result = CogTileEndpointService.BindRenderParameters(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeFalse();
        result.Spec.Expression.Should().NotBeNull();
        result.Spec.CanonicalHash.Should().NotBeNullOrEmpty();
    }

    [UnitTheory]
    [InlineData("color_formula", "gamma rgb 1.5")]
    [InlineData("algorithm", "hillshade")]
    [InlineData("algorithm_params", """{"z":1}""")]
    [InlineData("format", "png")]
    [InlineData("format", "jpeg")]
    public void BindQuery_UnsupportedCogRenderParameter_ReturnsUnsupportedParameter(string key, string value)
    {
        var result = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            [key] = value,
        }));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTheory]
    [InlineData("bidx", "1,2")]
    [InlineData("bidx", "1,2,3,4,5")]
    [InlineData("expression", "b1;b1")]
    public void BindQuery_UnsupportedOutputBandCount_ReturnsBandCountUnsupported(string key, string value)
    {
        var result = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            [key] = value,
        }));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("band_count_unsupported");
    }

    // protects=the file's own nodata value stays transparent when a tile is rescaled; fails_when=the declared code is
    // compared at another precision than the samples or drawn as a colour; no_claim=nodata in reprojected tiles.
    [UnitTest]
    public void ToBlock_Float32WithNoDataTagRoundedToDecimal_HidesNoDataPixels()
    {
        var samples = MemoryMarshal.AsBytes<float>([-9999.9f, 0f, 50f, 100f]).ToArray();
        var metadata = CreateMetadata(width: 4, height: 1, bandCount: 1) with { BitsPerSample = 32, PixelType = "float32", NoData = "-9999.9" };
        var spec = new RasterRenderSpec { IsDefault = false, Rescale = [new RasterRescaleRange(0, 100)] };

        var rgba = RasterBlockRenderer.RenderRgba(CogRenderedTileEncoder.ToBlock(samples, metadata, spec)!, spec, default);

        rgba.Should().Equal(0, 0, 0, 0, 0, 0, 0, 255, 128, 128, 128, 255, 255, 255, 255, 255);
    }

    // protects=a value the caller declares as nodata replaces the file's own; fails_when=the override is ignored or both
    // codes are hidden; no_claim=how nodata is chosen without the parameter.
    [UnitTest]
    public void ToBlock_NoDataParameter_ReplacesTheValueInTheFile()
    {
        var samples = MemoryMarshal.AsBytes<ushort>([100, 200]).ToArray();
        var metadata = CreateMetadata(width: 2, height: 1, bandCount: 1) with { BitsPerSample = 16, PixelType = "uint16", NoData = "100" };
        var spec = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            ["nodata"] = "200",
            ["rescale"] = "0,255",
        })).Spec!;

        var rgba = RasterBlockRenderer.RenderRgba(CogRenderedTileEncoder.ToBlock(samples, metadata, spec)!, spec, default);

        rgba.Should().Equal(100, 100, 100, 255, 0, 0, 0, 0);
    }

    // protects=a short tile is a failed read, not a picture; fails_when=missing samples are drawn; no_claim=damaged samples.
    [UnitTest]
    public void ToBlock_SamplesShorterThanTheTile_ReturnsNull()
        => CogRenderedTileEncoder.ToBlock(new byte[3], CreateMetadata(width: 2, height: 2, bandCount: 1), new RasterRenderSpec { IsDefault = false })
            .Should().BeNull();

    [UnitTest]
    public void DecodeAndFormat_JpegTileWithExpression_DecodesBeforeRendering()
    {
        var jpegBytes = EncodeSolidJpeg(new SolidJpegRequest
        {
            Width = 2,
            Height = 2,
            Red = 20,
            Green = 20,
            Blue = 20,
        });
        var metadata = CreateMetadata(width: 2, height: 2, bandCount: 3) with
        {
            Compression = "JPEG",
            PhotometricInterpretation = 6,
        };
        var spec = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "255-b1",
            ["rescale"] = "0,255",
        })).Spec!;
        var context = new CogTileDecodeContext
        {
            RegistrationId = 1,
            Tile = new TileIndex(0, 0, 0),
            Format = RasterFormat.JPEG,
            OutputFormat = CogTileOutputFormat.Jpeg,
            Metadata = metadata,
            Overview = new CogOverviewLevel(0, 2, 2, 0, [0], [jpegBytes.Length]),
            MetadataSource = "memory",
            RenderSpec = spec,
        };

        var result = CogTileDecoder.DecodeAndFormat(context, jpegBytes, NullLogger.Instance);

        result.Should().NotBeNull();
        result!.Value.ContentType.Should().Be("image/jpeg");
        using var decoded = SKBitmap.Decode(result.Value.Data);
        decoded.Should().NotBeNull();
        decoded!.GetPixel(0, 0).Red.Should().BeGreaterThan(200);
    }

    [UnitTest]
    public void BindQuery_DifferentExpressions_ProduceDistinctCanonicalHashes()
    {
        var first = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1+b2",
            ["rescale"] = "0,255",
        }));
        var second = CogTileEndpointService.BindRenderParameters(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1-b2",
            ["rescale"] = "0,255",
        }));

        first.Spec!.CanonicalHash.Should().NotBe(second.Spec!.CanonicalHash);
    }

    // protects=clients can tell what to correct; fails_when=the body loses the code or the place of the mistake, or the
    // registration is read first; no_claim=problems that depend on the file.
    [UnitTheory]
    [InlineData("?color_formula=gamma%20rgb%201.5", "unsupported_parameter", null, null)]
    [InlineData("?colormap_name=virids", "invalid_parameter", null, null)]
    [InlineData("?expression=b1;b1", "band_count_unsupported", null, null)]
    [InlineData("?bands=1&bidx=2", "conflicting_parameter", null, null)]
    [InlineData("?expression=b1%2B*2", "expression_invalid", 3, null)]
    [InlineData("?expressionJson=[%22band%22,0]", "expression_invalid", null, "/1")]
    public async Task HandleTileAsync_RefusedRenderParameter_ReturnsItsCodeAndPlace(
        string queryString, string code, int? position, string? place)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = Substitute.For<ICogStore>();
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Path = "/api/v1/cloud-rasters/1/tiles/WebMercatorQuad/0/0/0.png";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();

        var result = await CreateService(store, cache).HandleTileAsync(
            new CogTileRouteInput
            {
                Context = context,
                Id = 1,
                TileMatrixSetId = "WebMercatorQuad",
                Z = 0,
                X = 0,
                Y = 0,
                Format = "png",
            },
            CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        body.RootElement.GetProperty("code").GetString().Should().Be(code);
        ReadOptional(body, "position")?.GetInt32().Should().Be(position);
        ReadOptional(body, "jsonPointer")?.GetString().Should().Be(place);
        (ReadOptional(body, "position") is null, ReadOptional(body, "jsonPointer") is null).Should().Be((position is null, place is null));
        await store.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

    private static JsonElement? ReadOptional(JsonDocument body, string name)
        => body.RootElement.TryGetProperty(name, out var value) ? value : null;

    private static CogTileEndpointService CreateService(ICogStore store, IMemoryCache cache) => new(new CogTileEndpointDependencies
    {
        Store = store,
        Resolver = new CogTileResolver([], Substitute.For<ICogMetadataReader>(), store, cache, NullLogger<CogTileResolver>.Instance),
        GraphProvider = Substitute.For<IMetadataV2GraphProvider>(),
        LayerAccessAuthorizer = Substitute.For<ILayerAccessAuthorizer>(),
        ProblemWriter = new CogUnsupportedProblemWriter(
            new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(Substitute.For<IExecutionJobDefinitionRegistry>()))),
        TileMatrixSets = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions())),
    });

    private readonly record struct SolidJpegRequest
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte Red { get; init; }
        public required byte Green { get; init; }
        public required byte Blue { get; init; }
    }

    private static byte[] EncodeSolidJpeg(SolidJpegRequest request)
    {
        var info = new SKImageInfo(request.Width, request.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var pixelCount = request.Width * request.Height;
        var rgba = new byte[pixelCount * 4];
        for (var i = 0; i < pixelCount; i++)
        {
            rgba[i * 4] = request.Red;
            rgba[(i * 4) + 1] = request.Green;
            rgba[(i * 4) + 2] = request.Blue;
            rgba[(i * 4) + 3] = 255;
        }

        Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        return encoded.ToArray();
    }

    private static QueryCollection BuildQuery(Dictionary<string, StringValues> values)
        => new(values);

    private static CogMetadata CreateMetadata(int width, int height, int bandCount) => new(
        Width: width,
        Height: height,
        BandCount: bandCount,
        PixelType: "uint8",
        Srid: 3857,
        Compression: "NONE",
        TileWidth: width,
        TileHeight: height,
        OverviewLevels: [],
        Extent: new RasterExtent { XMin = 0, YMin = 0, XMax = width, YMax = height, Srid = 3857 });
}
