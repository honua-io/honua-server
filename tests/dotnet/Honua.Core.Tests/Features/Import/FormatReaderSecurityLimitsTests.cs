// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed class FormatReaderSecurityLimitsTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CsvFormatReader_SingleLongLineWithoutNewlinesExceedingCap_ThrowsInvalidOperationException()
    {
        var payload = new byte[CsvFormatReader.MaxRecordSizeBytes + 64];
        Array.Fill(payload, (byte)'x');
        await using var stream = new MemoryStream(payload);

        var act = async () =>
        {
            await foreach (var feature in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
            {
                _ = feature;
            }
        };

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*CSV record exceeds maximum size limit*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GdbTableReader_ReadBlobFieldWithIntMaxValueLength_DoesNotOverflow()
    {
        // Leading byte advances pos to 1 so pos + int.MaxValue would overflow signed Int32.
        // VarUInt encoding of 0x7FFFFFFF (int.MaxValue): 0xFF, 0xFF, 0xFF, 0xFF, 0x07.
        byte[] data = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0xAA, 0xBB];

        var result = GdbTableReader.ReadBlobField(data, pos: 1);

        result.Value.Should().BeNull();
        result.NextPosition.Should().Be(data.Length);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GdbTableReader_ReadUtf8StringValueWithIntMaxValueLength_DoesNotOverflow()
    {
        byte[] data = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x41, 0x42];

        var result = GdbTableReader.ReadUtf8StringValue(data, pos: 1);

        result.Value.Should().BeNull();
        result.NextPosition.Should().Be(data.Length);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GdbTableReader_ZeroLengthFieldFollowedByPopulatedField_PreservesSubsequentFieldPosition()
    {
        // Field 1: zero-length string/blob (varuint 0x00).
        // Field 2: 2-byte UTF-8 string "ok" (varuint 0x02, 'o', 'k').
        // Field 3: 2-byte blob [0xAB, 0xCD] (varuint 0x02, 0xAB, 0xCD).
        byte[] data = [0x00, 0x02, (byte)'o', (byte)'k', 0x00, 0x02, 0xAB, 0xCD];

        var emptyString = GdbTableReader.ReadUtf8StringValue(data, pos: 0);
        emptyString.Value.Should().BeNull();
        emptyString.NextPosition.Should().Be(1, "zero-length field must advance only past its length varuint");

        var nextString = GdbTableReader.ReadUtf8StringValue(data, emptyString.NextPosition);
        nextString.Value.Should().Be("ok");
        nextString.NextPosition.Should().Be(4);

        var emptyBlob = GdbTableReader.ReadBlobField(data, nextString.NextPosition);
        emptyBlob.Value.Should().BeNull();
        emptyBlob.NextPosition.Should().Be(5);

        var nextBlob = GdbTableReader.ReadBlobField(data, emptyBlob.NextPosition);
        nextBlob.Value.Should().Equal(0xAB, 0xCD);
        nextBlob.NextPosition.Should().Be(data.Length);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(new byte[] { 0x01, 0xAA }, 2, true)]
    [InlineData(new byte[] { 0x01, 0x85 }, 1, true)]
    [InlineData(new byte[] { 0x05, 0x01, 0x02 }, 0, true)]
    [InlineData(new byte[] { 0x02, 0x01, 0x02 }, 0, false)]
    public void GdbTableReader_PresentGeometryEndingBeforeItsBytes_IsCutShort(byte[] row, int geometryPosition, bool cutShort)
        => GdbTableReader.GeometryCutShort(row, geometryPosition).Should().Be(cutShort);

    [Trait("Tier", "Fast")]
    [Fact]
    public void GdbGeometryReader_NumPointsExceedingMaxVertices_IsUnreadableWithoutLargeAllocation()
    {
        var reader = AreaReader(new ImportLimits { MaxVertices = 16, MaxRings = 4 });
        // One ring of 32 points; only the vertex limit refuses it.
        var blob = AreaBlob(numPoints: 32, partSizes: []);

        var read = () => reader.ReadGeometry(blob);

        read.Should().Throw<UnreadableGeometryException>().WithMessage("*maximum allowed vertex count*");
        AreaReader(new ImportLimits { MaxVertices = 32, MaxRings = 4 }).ReadGeometry(blob).Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GdbGeometryReader_NumPartsExceedingMaxRings_IsUnreadableWithoutLargeAllocation()
    {
        var reader = AreaReader(new ImportLimits { MaxVertices = 64, MaxRings = 2 });
        // Five rings of four points; only the ring limit refuses it.
        var blob = AreaBlob(numPoints: 20, partSizes: [4, 4, 4, 4]);

        var read = () => reader.ReadGeometry(blob);

        read.Should().Throw<UnreadableGeometryException>().WithMessage("*excessive part counts*");
        AreaReader(new ImportLimits { MaxVertices = 64, MaxRings = 5 }).ReadGeometry(blob).Should().NotBeNull();
    }

    private static GdbGeometryReader AreaReader(ImportLimits limits)
        => new(new GeometryFactory(), new GdbGeometryDef { XYScale = 1, ZScale = 1, MScale = 1 }, limits);

    // ShptArea: point count, part count, a zero envelope, the sizes of all parts but the last, then
    // zero coordinate deltas, so every ring is closed and the blob decodes unless a limit refuses it.
    private static byte[] AreaBlob(byte numPoints, byte[] partSizes)
    {
        var blob = new byte[128];
        blob[0] = 5;
        blob[1] = numPoints;
        blob[2] = (byte)(partSizes.Length + 1);
        partSizes.CopyTo(blob, 7);
        return blob;
    }
}
