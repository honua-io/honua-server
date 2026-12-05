// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed class CogSupportMatrixTests
{
    private static readonly string FixtureDirectory =
        Path.Join(AppContext.BaseDirectory, "Raster", "CogParser", "Fixtures");

    public sealed record RejectedFamilyCase
    {
        public required string Compression { get; init; }

        public required int Predictor { get; init; }

        public required int Planar { get; init; }

        public required string PixelType { get; init; }

        public required int Bands { get; init; }

        public required int Photometric { get; init; }

        public required CogTileOutputFormat Format { get; init; }

        public required CogSupportDisposition Expected { get; init; }
    }

    public static TheoryData<RejectedFamilyCase> RejectedFamilies =>
    [
        new() { Compression = "PACKBITS", Predictor = 1, Planar = 1, PixelType = "uint8", Bands = 1, Photometric = 1, Format = CogTileOutputFormat.Png, Expected = CogSupportDisposition.UnsupportedCompression },
        new() { Compression = "DEFLATE", Predictor = 3, Planar = 1, PixelType = "float32", Bands = 1, Photometric = 1, Format = CogTileOutputFormat.Tiff, Expected = CogSupportDisposition.UnsupportedPredictor },
        new() { Compression = "DEFLATE", Predictor = 1, Planar = 2, PixelType = "uint8", Bands = 3, Photometric = 2, Format = CogTileOutputFormat.Png, Expected = CogSupportDisposition.UnsupportedSampleLayout },
        new() { Compression = "DEFLATE", Predictor = 1, Planar = 1, PixelType = "float32", Bands = 1, Photometric = 1, Format = CogTileOutputFormat.Png, Expected = CogSupportDisposition.UnsupportedOutputFormat },
        new() { Compression = "DEFLATE", Predictor = 1, Planar = 1, PixelType = "uint8", Bands = 1, Photometric = 3, Format = CogTileOutputFormat.WebP, Expected = CogSupportDisposition.UnsupportedOutputFormat },
        new() { Compression = "JPEG", Predictor = 1, Planar = 1, PixelType = "uint8", Bands = 3, Photometric = 2, Format = CogTileOutputFormat.Png, Expected = CogSupportDisposition.UnsupportedOutputFormat },
        new() { Compression = "JPEG", Predictor = 1, Planar = 1, PixelType = "uint8", Bands = 4, Photometric = 2, Format = CogTileOutputFormat.Jpeg, Expected = CogSupportDisposition.UnsupportedSampleLayout },
    ];

    [UnitTest]
    public async Task SupportedCells_EveryAdvertisedCell_HasFixtureAndEvaluatesAsDirectServe()
    {
        CogSupportMatrix.SupportedCells.Should().NotBeEmpty();
        var extractor = new CogMetadataExtractor();

        foreach (var cell in CogSupportMatrix.SupportedCells)
        {
            var fixturePath = Path.Join(FixtureDirectory, cell.FixtureName);
            File.Exists(fixturePath).Should().BeTrue($"advertised matrix cell '{cell.FixtureName}' must have a real fixture");

            var bytes = await File.ReadAllBytesAsync(fixturePath);
            var reader = CreateInMemoryReader(bytes);
            var metadata = await extractor.ReadMetadataAsync(reader, "fixtures", cell.FixtureName);

            metadata.Compression.Should().Be(cell.Compression);
            metadata.Srid.Should().Be(cell.Srid);
            metadata.BandCount.Should().Be(cell.BandCount);
            metadata.PixelType.Should().Be(cell.PixelType);
            metadata.PlanarConfiguration.Should().Be(cell.PlanarConfiguration);

            foreach (var format in cell.OutputFormats)
            {
                var evaluation = CogSupportMatrix.Evaluate(metadata, format);
                evaluation.IsSupported.Should().BeTrue(
                    $"fixture '{cell.FixtureName}' advertised output format {format}, reason: {evaluation.Reason}");
                evaluation.Disposition.Should().Be(CogSupportDisposition.DirectServe);
            }
        }
    }

    [UnitTest]
    public void Evaluate_Non3857Crs_FailsClosedWithPromotionHint()
    {
        var metadata = CreateBaseMetadata() with { Srid = 4326 };

        var evaluation = CogSupportMatrix.Evaluate(metadata, CogTileOutputFormat.Png);

        evaluation.IsSupported.Should().BeFalse();
        evaluation.Disposition.Should().Be(CogSupportDisposition.UnsupportedCrs);
        evaluation.Code.Should().Be("COG_UNSUPPORTED_CRS");
        evaluation.PromotionProcessId.Should().Be("raster.resample");
    }

    [UnitTest]
    public void EvaluateSource_UtmCrs_RefusesWithSelfServeRemedy()
    {
        var evaluation = CogSupportMatrix.EvaluateSource(CreateBaseMetadata() with { Srid = 32610 });

        evaluation.Code.Should().Be("COG_UNSUPPORTED_CRS");
        evaluation.Reason.Should().Contain("EPSG:32610").And.Contain("gdalwarp").And.NotContain("durable GDAL");
    }

    [UnitTest]
    public void EvaluateSource_JpegCompressedWebMercator_IsServableWhateverTheRequestedFormat()
    {
        var metadata = CreateBaseMetadata() with { Compression = "JPEG", BandCount = 3, PhotometricInterpretation = 2 };

        CogSupportMatrix.EvaluateSource(metadata).IsSupported.Should().BeTrue();
        CogSupportMatrix.Evaluate(metadata, CogTileOutputFormat.Png).IsSupported.Should().BeFalse();
    }

    [UnitTest]
    public void EvaluateSource_OffGridWebMercator_RefusesAsMisaligned()
    {
        const double halfTile = 20037508.342789244;
        var aligned = CreateBaseMetadata() with
        {
            Width = 512,
            Height = 512,
            OverviewLevels = [new CogOverviewLevel(0, 512, 512, 8, [64, 128, 192, 256], [64, 64, 64, 64])],
        };
        var shifted = aligned with
        {
            Extent = aligned.Extent with { XMin = aligned.Extent.XMin + (halfTile / 2), XMax = aligned.Extent.XMax + (halfTile / 2) },
        };

        CogSupportMatrix.EvaluateSource(aligned).IsSupported.Should().BeTrue();
        var refusal = CogSupportMatrix.EvaluateSource(shifted);
        refusal.Disposition.Should().Be(CogSupportDisposition.MisalignedGrid);
        refusal.Code.Should().Be("COG_MISALIGNED_GRID");
    }

    [UnitTest]
    public void EvaluateSource_FourBandJpeg_RefusesTheLayout()
    {
        var metadata = CreateBaseMetadata() with { Compression = "JPEG", BandCount = 4, PhotometricInterpretation = 5 };

        CogSupportMatrix.EvaluateSource(metadata).Code.Should().Be("COG_UNSUPPORTED_JPEG_LAYOUT");
    }

    [UnitTest]
    public void EvaluateTileMatrixSet_NonWebMercator_FailsClosedWithPromotionHint()
    {
        CogSupportMatrix.EvaluateTileMatrixSet("WebMercatorQuad").IsSupported.Should().BeTrue();
        CogSupportMatrix.EvaluateTileMatrixSet("GoogleMapsCompatible").IsSupported.Should().BeTrue();

        var rejected = CogSupportMatrix.EvaluateTileMatrixSet("WorldCRS84Quad");
        rejected.IsSupported.Should().BeFalse();
        rejected.Disposition.Should().Be(CogSupportDisposition.UnsupportedTileMatrixSet);
        rejected.PromotionProcessId.Should().Be("raster.resample");
    }

    [UnitTheory]
    [MemberData(nameof(RejectedFamilies))]
    public void Evaluate_RejectedFamilies_FailClosedWithExpectedDisposition(RejectedFamilyCase scenario)
    {
        var bitsPerSample = scenario.PixelType == "float32" ? 32 : 8;
        var metadata = CreateBaseMetadata() with
        {
            Compression = scenario.Compression,
            Predictor = scenario.Predictor,
            PlanarConfiguration = scenario.Planar,
            PixelType = scenario.PixelType,
            BitsPerSample = bitsPerSample,
            BandCount = scenario.Bands,
            PhotometricInterpretation = scenario.Photometric
        };

        var evaluation = CogSupportMatrix.Evaluate(metadata, scenario.Format);

        evaluation.IsSupported.Should().BeFalse();
        evaluation.Disposition.Should().Be(scenario.Expected);
        evaluation.PromotionProcessId.Should().Be("raster.resample");
    }

    [UnitTest]
    public void Evaluate_UntiledSource_FailsClosed()
    {
        var metadata = CreateBaseMetadata() with { TileWidth = 0, TileHeight = 0 };

        var evaluation = CogSupportMatrix.Evaluate(metadata, CogTileOutputFormat.Png);

        evaluation.IsSupported.Should().BeFalse();
        evaluation.Disposition.Should().Be(CogSupportDisposition.UntiledSource);
    }

    private static CogMetadata CreateBaseMetadata() => new(
        Width: 256,
        Height: 256,
        BandCount: 1,
        PixelType: "uint8",
        Srid: 3857,
        Compression: "DEFLATE",
        TileWidth: 256,
        TileHeight: 256,
        OverviewLevels: [new CogOverviewLevel(0, 256, 256, 8, [64], [128])],
        Extent: new RasterExtent { XMin = -20037508.342789244, YMin = -20037508.342789244, XMax = 20037508.342789244, YMax = 20037508.342789244, Srid = 3857 });

    private static ICloudRangeReader CreateInMemoryReader(byte[] data)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult((long)data.Length));
        reader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = "fixture-etag" }));
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(SliceBytes(data, call.ArgAt<long>(2), call.ArgAt<int>(3))));
        reader.ReadRangeStreamAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Stream>(new MemoryStream(SliceBytes(data, call.ArgAt<long>(2), call.ArgAt<int>(3)))));
        return reader;
    }

    private static byte[] SliceBytes(byte[] data, long offset, int length)
    {
        if (offset < 0 || offset >= data.Length)
        {
            return [];
        }

        var count = (int)Math.Min(length, data.Length - offset);
        return data.AsSpan((int)offset, count).ToArray();
    }
}
