// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Formats;
using NSubstitute;
using Xunit;
using static Honua.Core.Tests.Raster.CogParser.TiffTagReader;

namespace Honua.Core.Tests.Raster.ZarrParser;

// CF packing: physical value = stored value * scale_factor + add_offset, with the fill value in stored units.
public sealed class ZarrPackedValueTests
{
    private const string Root = "packed";
    private const string CfPacking = "\"scale_factor\":0.0015,\"add_offset\":270.0";
    private const double PhysicalSample = 288.5175;

    private static readonly short[] StoredSamples = [-32768, 12345, 0, 100];

    private static readonly ZarrPointSliceSelection[] Level = [new("temperature", "elevation", 500)];

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Tier", "Fast")]
    public async Task ReadPoint_PackedVariable_ReturnsPhysicalValueAndMasksStoredFill(int zarrFormat)
    {
        var store = await RegisterAsync(zarrFormat, CfPacking);
        var reader = new ZarrPointSliceReader(store.Registrations, new ZarrSubsetReader(), [store.Objects]);

        var sample = await reader.ReadAsync(7, 1.5, 1.5, 4326, Level);
        var fill = await reader.ReadAsync(7, 0.5, 1.5, 4326, Level);

        sample.Status.Should().Be(ZarrPointSliceReadStatus.Success, sample.Error);
        sample.Value.Should().BeApproximately(PhysicalSample, 1e-9);
        fill.Status.Should().Be(ZarrPointSliceReadStatus.Success, fill.Error);
        fill.Value.Should().BeNull();
    }

    [Theory]
    [InlineData("\"scale_factor\":0.5", 6172.5)]
    [InlineData("\"add_offset\":[5]", 12350)]
    [InlineData("\"units\":\"K\"", 12345)]
    [Trait("Tier", "Fast")]
    public async Task ReadPoint_PartialOrAbsentPacking_AppliesOnlyWhatIsDeclared(string attributes, double expected)
    {
        var store = await RegisterAsync(2, attributes);
        var reader = new ZarrPointSliceReader(store.Registrations, new ZarrSubsetReader(), [store.Objects]);

        var sample = await reader.ReadAsync(7, 1.5, 1.5, 4326, Level);

        sample.Value.Should().BeApproximately(expected, 1e-9);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSlice_PackedVariable_StretchesInPhysicalUnits()
    {
        var store = await RegisterAsync(2, CfPacking);
        var reader = new ZarrRasterSliceReader(store.Registrations, new ZarrSubsetReader(), [store.Objects]);
        var stretch = new RasterStretch { StretchType = RasterStretchType.MinMax, StatisticsMin = [270], StatisticsMax = [307.035] };

        var rendered = await reader.ReadAsync(7, new ZarrRasterSliceReadRequest(null, 4326, 2, 2, Level) { Stretch = stretch });

        rendered.Status.Should().Be(ZarrRasterSliceReadStatus.Success, rendered.Error);
        rendered.Rgba![3].Should().Be(0, "the stored fill is transparent");
        rendered.Rgba[4].Should().BeInRange(127, 128, "288.5175 K is half way through the requested range");
        rendered.Rgba[8].Should().Be(0, "270 K is the bottom of the requested range");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RenderGeoTiff_PackedVariable_WritesPhysicalFloatSamples()
    {
        var store = await RegisterAsync(2, CfPacking);
        ZarrTileSlicePlanner.TryPlan(store.Metadata, null, new ZarrTileBounds(0, 0, 2, 2), null, 0, 1024, out var slice, out var error)
            .Should().BeTrue(error);
        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters
        {
            Reader = store.Objects,
            Bucket = "bucket",
            RootPath = Root,
            Metadata = store.Metadata,
            Request = slice!.Plan.Request,
        });

        var tiff = ZarrGeoTiffRenderer.Render(subset, slice, new ZarrGeoTiffOutput { Extent = store.Metadata.Extent, Width = 2, Height = 2 });

        var fields = ReadFields(tiff);
        U16(fields[258]).Should().Be(64);
        U16(fields[339]).Should().Be(3, "physical values are IEEE floating point");
        Encoding.ASCII.GetString(fields[42113]).Should().Be("nan\0");
        var samples = tiff.AsSpan((int)U32(fields[273]));
        double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(samples)).Should().BeTrue();
        BinaryPrimitives.ReadDoubleLittleEndian(samples[8..]).Should().BeApproximately(PhysicalSample, 1e-9);
        ZarrGeoTiffRenderer.MeasureOutputBytes(slice, 2, 2).Should().Be(32);
    }

    [Theory]
    [InlineData("\"scale_factor\":\"0.01\"")]
    [InlineData("\"scale_factor\":0")]
    [InlineData("\"add_offset\":[1,2]")]
    [Trait("Tier", "Fast")]
    public async Task ReadMetadata_UnusablePacking_IsRejected(string attributes)
    {
        var read = () => RegisterAsync(2, attributes);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*temperature*");
    }

    private static async Task<PackedStore> RegisterAsync(int zarrFormat, string attributes)
    {
        var objects = new InMemoryZarrRangeReader(zarrFormat == 2 ? V2Objects(attributes) : V3Objects(attributes));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(objects, "bucket", Root);
        var registrations = Substitute.For<IZarrStore>();
        registrations.ListByLayerAsync(7, Arg.Any<CancellationToken>()).Returns(
        [
            new ZarrRegistration
            {
                Id = 1,
                LayerId = 7,
                Name = Root,
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                RootPath = Root,
                CreatedAt = DateTimeOffset.UnixEpoch,
                Metadata = metadata,
            },
        ]);
        return new PackedStore(registrations, objects, metadata);
    }

    private const string StoreAttributes = """
        {"variables":["temperature"],"crs_wkid":4326,"extent":[0,0,2,2],"primary_variable":"temperature",
         "x_dimension":"x","y_dimension":"y","axes":[{"name":"elevation","start":500,"end":500}]}
        """;

    private static Dictionary<string, byte[]> V2Objects(string attributes) => new()
    {
        [$"{Root}/.zgroup"] = Utf8("""{"zarr_format":2}"""),
        [$"{Root}/.zattrs"] = Utf8(StoreAttributes),
        [$"{Root}/temperature/.zarray"] = Utf8("""
            {"zarr_format":2,"shape":[1,2,2],"chunks":[1,2,2],"dtype":"<i2","compressor":null,"fill_value":-32768,"order":"C","filters":null}
            """),
        [$"{Root}/temperature/.zattrs"] = Utf8($$"""{"_ARRAY_DIMENSIONS":["elevation","y","x"],{{attributes}}}"""),
        [$"{Root}/temperature/0.0.0"] = StoredBytes(),
    };

    private static Dictionary<string, byte[]> V3Objects(string attributes) => new()
    {
        [$"{Root}/zarr.json"] = Utf8($$"""{"zarr_format":3,"node_type":"group","attributes":{{StoreAttributes}}}"""),
        [$"{Root}/temperature/zarr.json"] = Utf8($$"""
            {"zarr_format":3,"node_type":"array","shape":[1,2,2],"data_type":"int16",
             "chunk_grid":{"name":"regular","configuration":{"chunk_shape":[1,2,2]} },
             "chunk_key_encoding":{"name":"default"},"fill_value":-32768,
             "codecs":[{"name":"bytes","configuration":{"endian":"little"} }],
             "dimension_names":["elevation","y","x"],"attributes":{ {{attributes}} } }
            """),
        [$"{Root}/temperature/c/0/0/0"] = StoredBytes(),
    };

    private static byte[] StoredBytes()
    {
        var bytes = new byte[StoredSamples.Length * sizeof(short)];
        for (var index = 0; index < StoredSamples.Length; index++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(index * sizeof(short)), StoredSamples[index]);
        }

        return bytes;
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private sealed record PackedStore(IZarrStore Registrations, InMemoryZarrRangeReader Objects, ZarrStoreMetadata Metadata);
}
