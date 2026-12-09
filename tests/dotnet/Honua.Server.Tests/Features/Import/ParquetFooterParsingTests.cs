// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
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
}
