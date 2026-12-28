// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Formats;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public class ZarrSubsetReaderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_UncompressedSpansMultipleChunks_ReturnsContiguousRowMajor()
    {
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/temp",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 100 + c);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/temp");

        var request = new ZarrSubsetRequest
        {
            Variable = "temp",
            Start = new[] { 2, 2 },
            Stop = new[] { 6, 6 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/temp", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(4, 4);
        subset.DataType.Should().Be("<f4");
        subset.Data.Length.Should().Be(4 * 4 * sizeof(float));
        for (var r = 0; r < 4; r++)
        {
            for (var c = 0; c < 4; c++)
            {
                var globalRow = r + 2;
                var globalCol = c + 2;
                var expected = (float)globalRow * 100 + globalCol;
                var actual = BitConverter.ToSingle(subset.Data, (r * 4 + c) * sizeof(float));
                actual.Should().Be(expected, $"cell ({r},{c}) should reflect global ({globalRow},{globalCol})");
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_ZlibCompressed_DecodesCorrectly()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "datasets/grid",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c * 0.5f,
            srid: 4326,
            xMin: 0,
            yMin: 0,
            xMax: 8,
            yMax: 8);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/grid");

        var request = new ZarrSubsetRequest
        {
            Variable = "temperature",
            Start = new[] { 0, 0 },
            Stop = new[] { 5, 5 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/grid", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(5, 5);
        for (var r = 0; r < 5; r++)
        {
            for (var c = 0; c < 5; c++)
            {
                var expected = r + c * 0.5f;
                var actual = BitConverter.ToSingle(subset.Data, (r * 5 + c) * sizeof(float));
                actual.Should().Be(expected);
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_V3UncompressedCPrefixedChunks_ReturnsContiguousRowMajor()
    {
        var objects = ZarrFixtureBuilder.BuildV3SingleArray(
            root: "datasets/v3temp",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 100 + c,
            gzip: false);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/v3temp");

        var request = new ZarrSubsetRequest
        {
            Variable = "v3temp",
            Start = new[] { 2, 2 },
            Stop = new[] { 6, 6 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/v3temp", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(4, 4);
        subset.DataType.Should().Be("<f4");
        for (var r = 0; r < 4; r++)
        {
            for (var c = 0; c < 4; c++)
            {
                var globalRow = r + 2;
                var globalCol = c + 2;
                var expected = (float)globalRow * 100 + globalCol;
                var actual = BitConverter.ToSingle(subset.Data, (r * 4 + c) * sizeof(float));
                actual.Should().Be(expected, $"v3 cell ({r},{c}) should reflect global ({globalRow},{globalCol})");
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("little")]
    [InlineData("big")]
    public async Task ReadSubsetAsync_V3SingleByteEndianness_PreservesValues(string? endian)
    {
        const string root = "datasets/single-byte";
        var objects = ZarrFixtureBuilder.BuildV3SingleArray(root, 2, 2, 2, 2, (r, c) => 0, gzip: false);
        var document = System.Text.Json.Nodes.JsonNode.Parse(objects[root + "/zarr.json"])!;
        document["data_type"] = "uint8";
        document["codecs"] = System.Text.Json.Nodes.JsonNode.Parse("[{\"name\":\"bytes\"}]");
        if (endian is not null)
        {
            document["codecs"]![0]!["configuration"] = new System.Text.Json.Nodes.JsonObject { ["endian"] = endian };
        }
        objects[root + "/zarr.json"] = Encoding.UTF8.GetBytes(document.ToJsonString());
        objects[root + "/c/0/0"] = [1, 2, 3, 4];
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", root);

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = root, Metadata = metadata, Request = new ZarrSubsetRequest { Variable = "single-byte", Start = [0, 0], Stop = [2, 2] } });

        subset.Data.Should().Equal(1, 2, 3, 4);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_V3DoubleGzipPipeline_RejectedInsteadOfReturningCompressedSamples()
    {
        const string root = "datasets/double-gzip";
        var objects = ZarrFixtureBuilder.BuildV3SingleArray(root, 2, 2, 2, 2, (r, c) => r * 2 + c + 1, gzip: true);
        var document = System.Text.Json.Nodes.JsonNode.Parse(objects[root + "/zarr.json"])!;
        var codecs = document["codecs"]!.AsArray();
        codecs.Add(codecs[1]!.DeepClone());
        objects[root + "/zarr.json"] = Encoding.UTF8.GetBytes(document.ToJsonString());
        // A valid Zarr pipeline applies both gzip transforms. The old reader collapsed
        // them to one and returned the inner gzip header as floating-point samples.
        using (var encoded = new MemoryStream())
        {
            using (var gzip = new GZipStream(encoded, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(objects[root + "/c/0/0"]);
            }
            objects[root + "/c/0/0"] = encoded.ToArray();
        }
        var reader = new InMemoryZarrRangeReader(objects);
        var act = async () =>
        {
            var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", root);
            await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = root, Metadata = metadata, Request = new ZarrSubsetRequest { Variable = "double-gzip", Start = [0, 0], Stop = [2, 2] } });
        };

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_V3GzipCoded_DecodesCorrectly()
    {
        var objects = ZarrFixtureBuilder.BuildV3SingleArray(
            root: "datasets/v3gzip",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => r + c * 0.5f,
            gzip: true);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/v3gzip");
        metadata.Arrays[0].Compressor.Should().Be("gzip");

        var request = new ZarrSubsetRequest
        {
            Variable = "v3gzip",
            Start = new[] { 0, 0 },
            Stop = new[] { 5, 5 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/v3gzip", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(5, 5);
        for (var r = 0; r < 5; r++)
        {
            for (var c = 0; c < 5; c++)
            {
                var expected = r + c * 0.5f;
                var actual = BitConverter.ToSingle(subset.Data, (r * 5 + c) * sizeof(float));
                actual.Should().Be(expected);
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_OutOfBounds_Throws()
    {
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/bounds",
            rows: 4,
            cols: 4,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => 0f);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/bounds");

        var request = new ZarrSubsetRequest
        {
            Variable = "bounds",
            Start = new[] { 0, 0 },
            Stop = new[] { 5, 5 }
        };

        var act = () => new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/bounds", Metadata = metadata, Request = request });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_OversizedChunkDimensions_ThrowsBeforeAllocatingChunkBuffer()
    {
        // shape=[4,4] but chunks=[8200,8200] with dtype=<f4:
        //   chunkBytes = 8200 * 8200 * 4 = 268,960,000 > MaxBytesPerRequest (256 MiB)
        // The array total (4*4*4=64 bytes) is well under the total-bytes cap so
        // only the per-chunk guard stops the allocation.
        var objects = new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/huge/.zarray"] = System.Text.Encoding.UTF8.GetBytes(
                """{"chunks":[8200,8200],"compressor":null,"dtype":"<f4","fill_value":0,"filters":null,"order":"C","shape":[4,4],"zarr_format":2}""")
        };
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/huge");

        var request = new ZarrSubsetRequest
        {
            Variable = "huge",
            Start = new[] { 0, 0 },
            Stop = new[] { 4, 4 }
        };

        var act = () => new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/huge", Metadata = metadata, Request = request });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*chunk size*exceeds*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ResolveElementSize_ElementSizeExceedsMaxSupported_Throws()
    {
        var act = () => ZarrSubsetReader.ResolveElementSize("<f32");

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*element size*exceeds*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_Int64DtypeWithNonzeroFillValue_MissingChunkFillsCorrectly()
    {
        // Build a 4×4 <i8 array with fill_value=-9999. We deliberately omit the chunk
        // bytes from the in-memory store so the reader must fall back to FillWithFillValue.
        const long fillValue = -9999L;
        var objects = new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/int64/.zarray"] = System.Text.Encoding.UTF8.GetBytes(
                """{"chunks":[4,4],"compressor":null,"dtype":"<i8","fill_value":-9999,"filters":null,"order":"C","shape":[4,4],"zarr_format":2}""")
            // No chunk key "datasets/int64/0.0" — reader must use fill value.
        };
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/int64");

        var request = new ZarrSubsetRequest
        {
            Variable = "int64",
            Start = new[] { 0, 0 },
            Stop = new[] { 4, 4 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/int64", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(4, 4);
        subset.DataType.Should().Be("<i8");
        subset.Data.Length.Should().Be(4 * 4 * sizeof(long));

        // Every cell in the missing chunk must carry the declared fill value, not 0.
        for (var i = 0; i < 16; i++)
        {
            var actual = BitConverter.ToInt64(subset.Data, i * sizeof(long));
            actual.Should().Be(fillValue, $"cell {i} should be filled with {fillValue} (BH2-015)");
        }
    }


    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_UncompressedChunk_ReadLengthBoundedToChunkBytes()
    {
        // 4×4 chunk of <f4: chunkBytes = 4 * 4 * 4 = 64 bytes.
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/ceiling",
            rows: 4,
            cols: 4,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 4 + c);
        var trackingReader = new TrackingZarrRangeReader(new InMemoryZarrRangeReader(objects));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", "datasets/ceiling");

        var request = new ZarrSubsetRequest
        {
            Variable = "ceiling",
            Start = new[] { 0, 0 },
            Stop = new[] { 4, 4 }
        };

        await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = trackingReader, Bucket = "bucket", RootPath = "datasets/ceiling", Metadata = metadata, Request = request });

        const int expectedChunkBytes = 4 * 4 * sizeof(float); // 64 bytes
        trackingReader.SizeCalls.Should().Be(0, "chunk reads must not issue a redundant HEAD round-trip");
        trackingReader.RecordedLengths.Should().AllSatisfy(length =>
            length.Should().Be(expectedChunkBytes + 1,
                "single-GET bounded read must request at most chunkBytes + 1 (to detect oversized chunks without HEAD), never int.MaxValue/4"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_ChunkObjectLargerThanDeclaredSize_RejectsWithoutReadingFullPayload()
    {
        // Build a 2×2 <f4 store with 2×2 chunks (chunkBytes = 16 bytes).
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/oversized",
            rows: 2,
            cols: 2,
            chunkRows: 2,
            chunkCols: 2,
            sample: (r, c) => (float)r * 2 + c + 1); // values: 1, 2, 3, 4

        // Bloat the single chunk object to 1 MB (far beyond the 16-byte declared size).
        var bloatedData = new byte[1024 * 1024];
        var originalChunk = objects["datasets/oversized/0.0"];
        Array.Copy(originalChunk, bloatedData, originalChunk.Length);
        objects["datasets/oversized/0.0"] = bloatedData;

        var trackingReader = new TrackingZarrRangeReader(new InMemoryZarrRangeReader(objects));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", "datasets/oversized");

        var request = new ZarrSubsetRequest
        {
            Variable = "oversized",
            Start = new[] { 0, 0 },
            Stop = new[] { 2, 2 }
        };

        var act = () => new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = trackingReader, Bucket = "bucket", RootPath = "datasets/oversized", Metadata = metadata, Request = request });

        await act.Should().ThrowAsync<InvalidDataException>();
        trackingReader.SizeCalls.Should().Be(0);
        trackingReader.RecordedLengths.Should().Equal(
            [17],
            "an oversized uncompressed object must be detected with a single bounded read of chunkBytes + 1 instead of reading 1 MB");
    }


    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_UInt64DtypeWithNonzeroFillValue_MissingChunkFillsCorrectly()
    {
        // Build a 2×2 <u8 array with fill_value=42. Omit the chunk so fill path is exercised.
        const ulong fillValue = 42UL;
        var objects = new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/uint64/.zarray"] = System.Text.Encoding.UTF8.GetBytes(
                """{"chunks":[2,2],"compressor":null,"dtype":"<u8","fill_value":42,"filters":null,"order":"C","shape":[2,2],"zarr_format":2}""")
        };
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/uint64");

        var request = new ZarrSubsetRequest
        {
            Variable = "uint64",
            Start = new[] { 0, 0 },
            Stop = new[] { 2, 2 }
        };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/uint64", Metadata = metadata, Request = request });

        subset.Shape.Should().Equal(2, 2);
        subset.DataType.Should().Be("<u8");
        subset.Data.Length.Should().Be(2 * 2 * sizeof(ulong));

        for (var i = 0; i < 4; i++)
        {
            var actual = BitConverter.ToUInt64(subset.Data, i * sizeof(ulong));
            actual.Should().Be(fillValue, $"cell {i} should be filled with {fillValue} (BH2-015)");
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_FloatNaNStringFillValue_MissingChunkFillsWithNaN()
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/nan/.zarray"] = Encoding.UTF8.GetBytes(
                "{\"chunks\":[2,2],\"compressor\":null,\"dtype\":\"<f4\",\"fill_value\":\"NaN\",\"filters\":null,\"order\":\"C\",\"shape\":[2,2],\"zarr_format\":2}")
        };

        var metadata = await new ZarrMetadataExtractor()
            .ReadMetadataAsync(new InMemoryZarrRangeReader(objects), "bucket", "datasets/nan");

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = new InMemoryZarrRangeReader(objects), Bucket = "bucket", RootPath = "datasets/nan", Metadata = metadata, Request = new ZarrSubsetRequest { Variable = "nan", Start = [0, 0], Stop = [2, 2] } });

        for (var i = 0; i < 4; i++)
        {
            float.IsNaN(BitConverter.ToSingle(subset.Data, i * sizeof(float))).Should().BeTrue();
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_V2NestedDimensionSeparator_UsesSlashChunkKeys()
    {
        var raw = new byte[4 * sizeof(float)];
        for (var i = 0; i < 4; i++)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(7f), 0, raw, i * sizeof(float), sizeof(float));
        }

        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/nested/.zarray"] = Encoding.UTF8.GetBytes(
                "{\"chunks\":[2,2],\"compressor\":null,\"dimension_separator\":\"/\",\"dtype\":\"<f4\",\"fill_value\":-9999,\"filters\":null,\"order\":\"C\",\"shape\":[2,2],\"zarr_format\":2}"),
            ["datasets/nested/0/0"] = raw
        };
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/nested");

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/nested", Metadata = metadata, Request = new ZarrSubsetRequest { Variable = "nested", Start = [0, 0], Stop = [2, 2] } });

        subset.Data.Should().Equal(raw);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_IncompressibleCompressedChunk_ReadsFullObject()
    {
        var uncompressed = new byte[256 * 256];
        new Random(4215).NextBytes(uncompressed);
        byte[] compressed;
        using (var output = new MemoryStream())
        {
            using (var zlib = new ZLibStream(output, CompressionLevel.NoCompression, leaveOpen: true))
            {
                zlib.Write(uncompressed);
            }
            compressed = output.ToArray();
        }
        compressed.Length.Should().BeGreaterThan(uncompressed.Length);

        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["datasets/random/.zarray"] = Encoding.UTF8.GetBytes(
                "{\"chunks\":[256,256],\"compressor\":{\"id\":\"zlib\"},\"dtype\":\"|u1\",\"fill_value\":0,\"filters\":null,\"order\":\"C\",\"shape\":[256,256],\"zarr_format\":2}"),
            ["datasets/random/0.0"] = compressed
        };
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/random");

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/random", Metadata = metadata, Request = new ZarrSubsetRequest { Variable = "random", Start = [0, 0], Stop = [256, 256] } });

        subset.Data.Should().Equal(uncompressed);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_CustomPerChunkLimitExceeded_ThrowsZarrSubsetValidationException()
    {
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/chunkcap",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 8 + c);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/chunkcap");

        // 4x4 float32 chunk is 64 bytes; cap at 32 bytes to prove caller limits are enforced upfront.
        var limits = new ZarrSubsetReadLimits(MaxOutputBytes: 4096, MaxChunkBytes: 32, MaxWorkingSetBytes: 128);
        var request = new ZarrSubsetRequest { Variable = "chunkcap", Start = [0, 0], Stop = [4, 4] };

        var act = () => new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/chunkcap", Metadata = metadata, Request = request, Limits = limits });

        await act.Should().ThrowAsync<ZarrSubsetValidationException>()
            .WithMessage("*chunk size*exceeds*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_TightWorkingSetBudget_StillDecodesMultiChunkSubsetSequentially()
    {
        var objects = ZarrFixtureBuilder.BuildSingleVariableUncompressed(
            root: "datasets/workingset",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: (r, c) => (float)r * 10 + c);
        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", "datasets/workingset");

        // 64-byte chunks with 64-byte working-set budget forces MaxDegreeOfParallelism = 1.
        var limits = new ZarrSubsetReadLimits(MaxOutputBytes: 1024, MaxChunkBytes: 128, MaxWorkingSetBytes: 64);
        var request = new ZarrSubsetRequest { Variable = "workingset", Start = [0, 0], Stop = [8, 8] };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters { Reader = reader, Bucket = "bucket", RootPath = "datasets/workingset", Metadata = metadata, Request = request, Limits = limits });

        subset.Shape.Should().Equal(8, 8);
        BitConverter.ToSingle(subset.Data, (7 * 8 + 7) * sizeof(float)).Should().Be(77f);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadSubsetAsync_ChunkEndingPastIntMaxValue_CopiesTailElementWithoutOverflow()
    {
        const int chunkSize = 1024;
        const int targetIndex = int.MaxValue - 1;
        var (reader, metadata) = BuildTailChunkFixture(chunkSize, targetIndex, 1234.5f);
        var request = new ZarrSubsetRequest { Variable = "arr", Start = [targetIndex], Stop = [int.MaxValue] };

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters
        {
            Reader = reader,
            Bucket = "bucket",
            RootPath = "datasets/big",
            Metadata = metadata,
            Request = request
        });

        subset.Shape.Should().Equal(1);
        BitConverter.ToSingle(subset.Data, 0).Should().Be(1234.5f);
    }

    private static (InMemoryZarrRangeReader Reader, ZarrStoreMetadata Metadata) BuildTailChunkFixture(
        int chunkSize, int targetIndex, float sample)
    {
        var lastChunkIndex = (int.MaxValue - 1) / chunkSize;
        var localIndex = (int)(targetIndex - ((long)lastChunkIndex * chunkSize));
        var chunkBytes = new byte[chunkSize * sizeof(float)];
        BitConverter.TryWriteBytes(chunkBytes.AsSpan(localIndex * sizeof(float), sizeof(float)), sample);
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [$"datasets/big/arr/{lastChunkIndex}"] = chunkBytes };
        var array = new ZarrArrayMetadata(
            "arr", ZarrFormatVersion.V2, "arr", [int.MaxValue], [chunkSize], "<f4", "C", null, 0f, ["x"], ZarrChunkKeyEncoding.V2);
        var metadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 4326, new RasterExtent { XMin = 0, YMin = 0, XMax = 1, YMax = 1 }, [array], "arr", "x", null, null);
        return (new InMemoryZarrRangeReader(objects), metadata);
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────────

    private sealed class TrackingZarrRangeReader(ICloudRangeReader inner) : ICloudRangeReader
    {
        private readonly List<int> _lengths = new();

        public IReadOnlyList<int> RecordedLengths => _lengths;

        public int SizeCalls { get; private set; }

        public CloudStorageProvider Provider => inner.Provider;

        public Task<byte[]> ReadRangeAsync(
            string bucket, string key, long offset, int length,
            CancellationToken cancellationToken = default)
        {
            _lengths.Add(length);
            return inner.ReadRangeAsync(bucket, key, offset, length, cancellationToken);
        }

        public Task<Stream> ReadRangeStreamAsync(
            string bucket, string key, long offset, int length,
            CancellationToken cancellationToken = default)
            => inner.ReadRangeStreamAsync(bucket, key, offset, length, cancellationToken);

        public Task<long> GetObjectSizeAsync(
            string bucket, string key,
            CancellationToken cancellationToken = default)
        {
            SizeCalls++;
            return inner.GetObjectSizeAsync(bucket, key, cancellationToken);
        }
    }
}
