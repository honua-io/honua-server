// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Scene.PointCloud;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.PointCloud;

public sealed class CopcSourceMetadataReaderTests
{
    [UnitTest]
    public async Task ReadAsync_GenuineCopc_ReadsNativeMetadataWithoutPointChunks()
    {
        var bytes = Fixture();
        var ranges = new List<(long Offset, int Length)>();
        var metadata = await CopcSourceMetadataReader.ReadAsync((offset, length, _) =>
        {
            ranges.Add((offset, length));
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(bytes.AsMemory((int)offset, length));
        }, bytes.Length);

        metadata.Header.PointCount.Should().Be(3UL);
        metadata.Header.PointDataRecordFormat.Should().Be(6);
        metadata.Header.MinX.Should().BeApproximately(9.9999989, 1e-10);
        metadata.Header.MaxZ.Should().Be(31.375);
        metadata.CoordinateSystemWkt.Should().Contain("WGS 84");
        metadata.RootHierarchyOffset.Should().Be(1406UL);
        metadata.RootHierarchySize.Should().Be(32UL);
        ranges.Should().OnlyContain(range => range.Length <= 589 && range.Offset + range.Length <= 1207 ||
            range.Offset >= 1346 && range.Offset + range.Length <= bytes.Length);
        ranges.Sum(range => range.Length).Should().BeLessThan(bytes.Length);
    }

    [UnitTest]
    public async Task ReadAsync_ReservedCopcInfoField_RejectsMalformedIdentity()
    {
        var bytes = Fixture();
        bytes[429 + 72] = 1;

        Func<Task> read = async () => { await Read(bytes); };

        (await read.Should().ThrowAsync<LasFormatException>()).Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public async Task ReadAsync_RootHierarchyOutsideRecord_RejectsMalformedRange()
    {
        var bytes = Fixture();
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(429 + 40, 8), 1207);

        Func<Task> read = async () => { await Read(bytes); };

        await read.Should().ThrowAsync<LasFormatException>();
    }

    [UnitTest]
    public async Task ReadAsync_ShortSourceRead_RejectsWithoutDecodingPoints()
    {
        var bytes = Fixture();
        Func<Task> read = async () =>
        {
            await CopcSourceMetadataReader.ReadAsync(
                (offset, length, _) => ValueTask.FromResult<ReadOnlyMemory<byte>>(
                    bytes.AsMemory((int)offset, length - 1)), bytes.Length);
        };

        await read.Should().ThrowAsync<LasFormatException>();
    }

    private static ValueTask<CopcSourceMetadata> Read(byte[] bytes)
        => CopcSourceMetadataReader.ReadAsync(
            (offset, length, _) => ValueTask.FromResult<ReadOnlyMemory<byte>>(
                bytes.AsMemory((int)offset, length)), bytes.Length);

    private static byte[] Fixture()
        => File.ReadAllBytes(Path.Join(AppContext.BaseDirectory,
            "Features", "Scene", "PointCloud", "Fixtures", "source-format6.copc.laz"));
}
