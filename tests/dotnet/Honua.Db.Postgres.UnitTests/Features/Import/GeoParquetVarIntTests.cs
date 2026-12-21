// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class GeoParquetVarIntTests
{
    [UnitTheory]
    [InlineData(0x10)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    public void TryParsePageHeader_VarUInt32OverflowOnFinalByte_ThrowsInvalidDataException(byte finalByte)
    {
        // Field 1 (pageType, i32) with 5-byte varint whose final byte sets bits beyond bit 31.
        byte[] payload = [0x15, 0x80, 0x80, 0x80, 0x80, finalByte, 0x15, 0x00, 0x15, 0x00, 0x00];

        var act = () => GeoParquetReader.TryParsePageHeader(payload, out _);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*varint32*");
    }

    [UnitTheory]
    [InlineData(0x02)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    public void TryParsePageHeader_VarUInt64OverflowOnFinalByte_ThrowsInvalidDataException(byte finalByte)
    {
        // Fields 1..3 = 0, then unknown field 9 (delta 6, i64 = 0x66) with overflowing 10-byte varint.
        byte[] payload =
        [
            0x15, 0x00, 0x15, 0x00, 0x15, 0x00,
            0x66,
            0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, finalByte,
            0x00
        ];

        var act = () => GeoParquetReader.TryParsePageHeader(payload, out _);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*varint64*");
    }

    [UnitTest]
    public void TryParsePageHeader_MaxValidVarUInt32AndVarUInt64_ParsesSuccessfully()
    {
        byte[] payload =
        [
            0x15, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F,
            0x15, 0x00,
            0x15, 0x00,
            0x66,
            0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01,
            0x00
        ];

        var parsed = GeoParquetReader.TryParsePageHeader(payload, out var header);

        parsed.Should().BeTrue();
        header.PageType.Should().Be(int.MinValue);
    }

    [UnitTest]
    public void TryParsePageHeader_TruncatedVarInts_ReturnsFalse()
    {
        byte[] truncated32 = [0x15, 0x80, 0x80, 0x80, 0x80];
        byte[] truncated64 =
        [
            0x15, 0x00, 0x15, 0x00, 0x15, 0x00,
            0x66,
            0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80
        ];

        GeoParquetReader.TryParsePageHeader(truncated32, out _).Should().BeFalse();
        GeoParquetReader.TryParsePageHeader(truncated64, out _).Should().BeFalse();
    }
}
