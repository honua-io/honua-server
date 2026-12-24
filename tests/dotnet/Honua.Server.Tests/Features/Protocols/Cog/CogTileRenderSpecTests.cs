// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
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

        var result = CogTileRenderProcessor.BindQuery(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeFalse();
        result.Spec.Expression.Should().NotBeNull();
        result.Spec.CanonicalHash.Should().NotBeNullOrEmpty();
    }

    [UnitTheory]
    [InlineData("color_formula", "gamma rgb 1.5")]
    [InlineData("colormap_name", "viridis")]
    [InlineData("colormap", """{"0":[0,0,0,255]}""")]
    [InlineData("colormap", """[[[0,5],[0,0,0,255]]]""")]
    [InlineData("algorithm", "hillshade")]
    [InlineData("algorithm_params", """{"z":1}""")]
    [InlineData("nodata", "0")]
    [InlineData("resampling", "bilinear")]
    [InlineData("return_mask", "false")]
    [InlineData("format", "png")]
    [InlineData("format", "jpeg")]
    public void BindQuery_UnsupportedCogRenderParameter_ReturnsUnsupportedParameter(string key, string value)
    {
        var result = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            [key] = value,
        }));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTheory]
    [InlineData("bidx", "1,2")]
    [InlineData("bidx", "1,2,3,4")]
    [InlineData("expression", "b1;b1")]
    [InlineData("expression", "b1;b1;b1;b1")]
    public void BindQuery_UnsupportedOutputBandCount_ReturnsUnsupportedParameter(string key, string value)
    {
        var result = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            [key] = value,
        }));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTest]
    public void Apply_NdviExpressionWithRescale_ProducesScaledSingleBandOutput()
    {
        var metadata = CreateMetadata(width: 2, height: 1, bandCount: 2);
        byte[] samples = [100, 0, 50, 150];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "(b1-b2)/(b1+b2)",
            ["rescale"] = "-1,1",
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BandCount.Should().Be(1);
        rendered.Metadata.BitsPerSample.Should().Be(8);
        rendered.Metadata.NoData.Should().BeNull();
        rendered.Samples.Should().Equal(255, 64);
    }

    [UnitTest]
    public void Apply_BandSelection_ReordersRequestedBands()
    {
        var metadata = CreateMetadata(width: 1, height: 1, bandCount: 3);
        byte[] samples = [10, 20, 30];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = new(["3", "2", "1"]),
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BandCount.Should().Be(3);
        rendered.Samples.Should().Equal(30, 20, 10);
    }

    [UnitTest]
    public void Apply_UInt16BandOnlySelection_PreservesSourcePrecisionAndStretch()
    {
        var metadata = CreateMetadata(width: 2, height: 1, bandCount: 1) with
        {
            BitsPerSample = 16,
            PixelType = "uint16",
            PhotometricInterpretation = 1,
            NoData = "65535",
        };
        var samples = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(0, 2), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(2, 2), 2000);
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = "1",
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BitsPerSample.Should().Be(16);
        rendered.Metadata.PixelType.Should().Be("uint16");
        rendered.Metadata.NoData.Should().Be("65535");
        rendered.Samples.Should().Equal(samples);
        var rgba = CogTileEncoder.DecodeToRgba8888(rendered.Samples, rendered.Metadata);
        rgba.Should().NotBeNull();
        rgba![0].Should().Be(0);
        rgba[4].Should().Be(255);
    }

    [UnitTest]
    public void Apply_UInt16WithNoDataAndRescale_RemapsNoDataToZeroAndEncodesPng()
    {
        var metadata = CreateMetadata(width: 3, height: 1, bandCount: 1) with
        {
            BitsPerSample = 16,
            PixelType = "uint16",
            PhotometricInterpretation = 1,
            NoData = "65535",
        };
        var samples = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(2, 2), 10000);
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(4, 2), 65535);
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = "1",
            ["rescale"] = "0,10000",
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BitsPerSample.Should().Be(8);
        rendered.Metadata.NoData.Should().Be("0");
        rendered.Samples.Should().Equal(1, 255, 0);
        CogTileEncoder.EncodePng(rendered.Samples, rendered.Metadata).Should().NotBeNull();
    }

    [UnitTest]
    public void Apply_UInt16WithInRangeNoDataAndRescale_PreservesValiditySeparately()
    {
        var metadata = CreateMetadata(width: 2, height: 1, bandCount: 1) with
        {
            BitsPerSample = 16,
            PixelType = "uint16",
            PhotometricInterpretation = 1,
            NoData = "100",
        };
        var samples = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(2, 2), 100);
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["rescale"] = "0,10000",
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.NoData.Should().Be("0");
        rendered.Samples.Should().Equal(1, 0);
    }

    [UnitTest]
    public void Apply_TwoBandPipelineSelection_RemainsAvailableInSharedPipeline()
    {
        var metadata = CreateMetadata(width: 1, height: 1, bandCount: 3);
        byte[] samples = [10, 20, 30];
        var bound = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["bidx"] = ["3", "1"],
        });

        var rendered = RasterSampleRenderPipeline.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BandCount.Should().Be(2);
        rendered.Samples.Should().Equal(30, 10);
    }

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
        var spec = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "255-b1",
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
    public void Apply_OutOfRangeBand_ReturnsNull()
    {
        var metadata = CreateMetadata(width: 1, height: 1, bandCount: 2);
        byte[] samples = [10, 20];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = "3",
        }));

        CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!).Should().BeNull();
    }

    [UnitTest]
    public void BindQuery_DifferentExpressions_ProduceDistinctCanonicalHashes()
    {
        var first = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1+b2",
        }));
        var second = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1-b2",
        }));

        first.Spec!.CanonicalHash.Should().NotBe(second.Spec!.CanonicalHash);
    }

    [UnitTheory]
    [InlineData("?color_formula=gamma%20rgb%201.5")]
    [InlineData("?colormap_name=viridis")]
    [InlineData("?expression=b1;b1")]
    public async Task HandleTileAsync_UnsupportedRenderParameter_ReturnsBadRequest(string queryString)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = Substitute.For<ICogStore>();
        var resolver = new CogTileResolver(
            [],
            Substitute.For<ICogMetadataReader>(),
            store,
            cache,
            NullLogger<CogTileResolver>.Instance);
        var service = new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = store,
            Resolver = resolver,
            GraphProvider = Substitute.For<IMetadataV2GraphProvider>(),
            LayerAccessAuthorizer = Substitute.For<ILayerAccessAuthorizer>(),
            ProblemWriter = new CogUnsupportedProblemWriter(
                new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(Substitute.For<IExecutionJobDefinitionRegistry>()))),
            TileMatrixSets = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions())),
        });
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(queryString);

        var result = await service.HandleTileAsync(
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

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await store.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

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
