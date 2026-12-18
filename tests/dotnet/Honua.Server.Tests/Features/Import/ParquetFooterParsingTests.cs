// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Import;

[Protocol(TestProtocols.TestQuality)]
public sealed class ParquetFooterParsingTests
{
    private const byte ListFieldOne = 0x19;
    private const byte OneListElement = 0x19;

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_ListsNestedPastTheDepthLimit_IsRefusedAsInvalidData()
    {
        var footer = new byte[100_000];
        footer[0] = ListFieldOne;
        footer.AsSpan(1).Fill(OneListElement);

        var act = () => ThriftCompactStruct.Read(footer);

        act.Should().Throw<InvalidDataException>().WithMessage("*nesting is too deep*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_FooterFromAnotherWriter_EncodesBackByteForByte()
    {
        var file = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "TestData", "GeoParquet", "v2-gdal-native-3857.parquet"));
        using var stream = new MemoryStream(file);
        var (metadata, footerStart) = ParquetFooter.Read(stream);

        ParquetFooter.Encode(metadata).Should().Equal(file[(int)footerStart..]);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_OversizedFooterDeclaredInTrailer_RefusesBeforeAllocatingFooterBuffer()
    {
        var oversizedFooterLength = ParquetFooter.MaxFooterBytes + 1;
        using var stream = new SparseParquetFooterStream(oversizedFooterLength);

        var act = () => ParquetFooter.Read(stream);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*exceeds the maximum allowed size*");
        stream.ReadFooterBodyAttempted.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_ThriftPayloadExceedingElementBudget_ThrowsInvalidDataException()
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

    [UnitTest]
    [Operation(Operations.Import)]
    public void CreateAnnotatedAndPhysicalStreams_ProducesValidFooterStreamsInSinglePass()
    {
        var file = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "TestData", "GeoParquet", "v2-gdal-native-3857.parquet"));
        using var stream = new MemoryStream(file);

        var (annotated, physical) = ParquetNetCompatibleFooter.CreateAnnotatedAndPhysicalStreams(stream);
        using var annotatedScope = annotated;
        using var physicalScope = physical;

        ParquetFooter.Read(annotated).Metadata.Should().NotBeNull();
        ParquetFooter.Read(physical).Metadata.Should().NotBeNull();
    }
}
