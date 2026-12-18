// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class ParquetFooterHardeningTests
{
    [UnitTest]
    public void Read_OversizedFooterDeclaredInTrailer_ThrowsBeforeAllocatingFooterBuffer()
    {
        var oversizedLength = ParquetFooter.MaxFooterBytes + 1;
        using var stream = new SparseParquetFooterStream(oversizedLength);

        var act = () => ParquetFooter.Read(stream);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*exceeds the maximum allowed size*");
        stream.ReadFooterBodyAttempted.Should().BeFalse();
    }

    [UnitTest]
    public void Read_ShortStreamUnderMinimumParquetLength_ThrowsInvalidDataException()
    {
        using var stream = new MemoryStream("PAR1"u8.ToArray());

        var act = () => ParquetFooter.Read(stream);

        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    public void Read_ThriftPayloadExceedingMaxElementCount_ThrowsInvalidDataException()
    {
        var payload = new List<byte> { 0x19, 0xF3 };
        var count = (ulong)(ThriftCompactStruct.MaxElementCount + 1);
        while (count >= 0x80)
        {
            payload.Add((byte)(count | 0x80));
            count >>= 7;
        }

        payload.Add((byte)count);

        var act = () => ThriftCompactStruct.Read(payload.ToArray());

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*maximum allowed element count*");
    }
}
