// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Xunit;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed class CogSupportMatrixTests
{
    private static readonly string FixtureDirectory =
        Path.Join(AppContext.BaseDirectory, "Raster", "CogParser", "Fixtures");

    [Fact]
    public async Task SupportedCells_EveryAdvertisedCell_HasFixtureAndEvaluatesAsDirectServe()
    {
        CogSupportMatrix.SupportedCells.Should().NotBeEmpty();
        var extractor = new CogMetadataExtractor();

        foreach (var cell in CogSupportMatrix.SupportedCells)
        {
            var fixturePath = Path.Join(FixtureDirectory, cell.FixtureName);
            File.Exists(fixturePath).Should().BeTrue($"advertised matrix cell '{cell.FixtureName}' must have a real fixture");

            var bytes = await File.ReadAllBytesAsync(fixturePath);
            var reader = new InMemoryRangeReader(bytes);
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

    [Fact]
    public void Evaluate_Non3857Crs_FailsClosedWithPromotionHint()
    {
        var metadata = CreateBaseMetadata() with { Srid = 4326 };

        var evaluation = CogSupportMatrix.Evaluate(metadata, CogTileOutputFormat.Png);

        evaluation.IsSupported.Should().BeFalse();
        evaluation.Disposition.Should().Be(CogSupportDisposition.UnsupportedCrs);
        evaluation.Code.Should().Be("COG_UNSUPPORTED_CRS");
        evaluation.PromotionProcessId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void EvaluateTileMatrixSet_NonWebMercator_FailsClosedWithPromotionHint()
    {
        CogSupportMatrix.EvaluateTileMatrixSet("WebMercatorQuad").IsSupported.Should().BeTrue();
        CogSupportMatrix.EvaluateTileMatrixSet("GoogleMapsCompatible").IsSupported.Should().BeTrue();

        var rejected = CogSupportMatrix.EvaluateTileMatrixSet("WorldCRS84Quad");
        rejected.IsSupported.Should().BeFalse();
        rejected.Disposition.Should().Be(CogSupportDisposition.UnsupportedTileMatrixSet);
        rejected.PromotionProcessId.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("PACKBITS", 1, 1, "uint8", 1, 1, CogTileOutputFormat.Png, CogSupportDisposition.UnsupportedCompression)]
    [InlineData("DEFLATE", 3, 1, "float32", 1, 1, CogTileOutputFormat.Tiff, CogSupportDisposition.UnsupportedPredictor)]
    [InlineData("DEFLATE", 1, 2, "uint8", 3, 2, CogTileOutputFormat.Png, CogSupportDisposition.UnsupportedSampleLayout)]
    [InlineData("DEFLATE", 1, 1, "float32", 1, 1, CogTileOutputFormat.Png, CogSupportDisposition.UnsupportedOutputFormat)]
    [InlineData("DEFLATE", 1, 1, "uint8", 1, 3, CogTileOutputFormat.WebP, CogSupportDisposition.UnsupportedOutputFormat)]
    [InlineData("JPEG", 1, 1, "uint8", 3, 2, CogTileOutputFormat.Png, CogSupportDisposition.UnsupportedOutputFormat)]
    [InlineData("JPEG", 1, 1, "uint8", 4, 2, CogTileOutputFormat.Jpeg, CogSupportDisposition.UnsupportedSampleLayout)]
    public void Evaluate_RejectedFamilies_FailClosedWithExpectedDisposition(
        string compression,
        int predictor,
        int planar,
        string pixelType,
        int bands,
        int photometric,
        CogTileOutputFormat format,
        CogSupportDisposition expected)
    {
        var bitsPerSample = pixelType == "float32" ? 32 : 8;
        var metadata = CreateBaseMetadata() with
        {
            Compression = compression,
            Predictor = predictor,
            PlanarConfiguration = planar,
            PixelType = pixelType,
            BitsPerSample = bitsPerSample,
            BandCount = bands,
            PhotometricInterpretation = photometric
        };

        var evaluation = CogSupportMatrix.Evaluate(metadata, format);

        evaluation.IsSupported.Should().BeFalse();
        evaluation.Disposition.Should().Be(expected);
        evaluation.PromotionProcessId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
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

    private sealed class InMemoryRangeReader(byte[] data) : ICloudRangeReader
    {
        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        {
            if (offset < 0 || offset >= data.Length)
            {
                return Task.FromResult(Array.Empty<byte>());
            }

            var count = (int)Math.Min(length, data.Length - offset);
            return Task.FromResult(data.AsSpan((int)offset, count).ToArray());
        }

        public async Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => new MemoryStream(await ReadRangeAsync(bucket, key, offset, length, cancellationToken).ConfigureAwait(false));

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult((long)data.Length);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = "fixture-etag" });
    }
}
