// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class CsvFormatReaderEncodingTests
{
    private const string Header = "name,lon,lat\n";
    private const string Row = "Café Peña,-157.8,21.3\n";
    private const string ExpectedName = "Café Peña";

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_ValidUtf8WithoutBom_DecodesAsUtf8()
    {
        var result = await ReadNameAsync(Encoding.UTF8.GetBytes(Header + Row), options: null);

        result.Name.Should().Be(ExpectedName);
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_Utf8WithBom_DecodesAsUtf8()
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(Header + Row)).ToArray();

        var result = await ReadNameAsync(bytes, options: null);

        result.Name.Should().Be(ExpectedName);
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_Utf16LittleEndianWithBom_DecodesAsUtf16()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Header + Row)).ToArray();

        var result = await ReadNameAsync(bytes, options: null);

        result.Name.Should().Be(ExpectedName);
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_Windows1252WithoutBom_FallsBackToWindows1252AndReportsIt()
    {
        var result = await ReadNameAsync(Windows1252Bytes(Header + Row), options: null);

        result.Name.Should().Be(ExpectedName);
        result.Diagnostics.FallbackEncodingName.Should().Be("windows-1252");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_ExplicitShiftJisEncoding_DecodesShiftJis()
    {
        byte[] tokyoShiftJis = [0x93, 0x8C, 0x8B, 0x9E];
        var bytes = Encoding.ASCII.GetBytes(Header)
            .Concat(tokyoShiftJis)
            .Concat(Encoding.ASCII.GetBytes(",139.69,35.68\n"))
            .ToArray();

        var result = await ReadNameAsync(bytes, new CsvImportOptions { Encoding = "shift_jis" });

        result.Name.Should().Be("東京");
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_ExplicitCodePageNumber_DecodesThatCodePage()
    {
        var result = await ReadNameAsync(Windows1252Bytes(Header + Row), new CsvImportOptions { Encoding = "1252" });

        result.Name.Should().Be(ExpectedName);
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_ExplicitUtf8WithInvalidBytes_FailsInsteadOfReplacingText()
    {
        var act = () => ReadNameAsync(Windows1252Bytes(Header + Row), new CsvImportOptions { Encoding = "utf-8" });

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*not valid utf-8*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_UnknownEncodingName_FailsWithOptionsError()
    {
        var act = () => ReadNameAsync(Encoding.UTF8.GetBytes(Header + Row), new CsvImportOptions { Encoding = "klingon-1" });

        (await act.Should().ThrowAsync<CsvImportOptionsException>()).WithMessage("*klingon-1*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadStreamingAsync_Utf8CharacterAcrossTheScanBuffer_StaysUtf8()
    {
        var padding = new string('a', (64 * 1024) - Header.Length - 1);
        var bytes = Encoding.UTF8.GetBytes(Header + padding + "é,-157.8,21.3\n");

        var result = await ReadNameAsync(bytes, options: null);

        result.Name.Should().Be(padding + "é");
        result.Diagnostics.FallbackEncodingName.Should().BeNull();
    }

    private static byte[] Windows1252Bytes(string text)
        => text.Select(character => character switch
        {
            'é' => (byte)0xE9,
            'ñ' => (byte)0xF1,
            _ => (byte)character
        }).ToArray();

    private static async Task<(string? Name, CsvGeometryDiagnostics Diagnostics)> ReadNameAsync(
        byte[] bytes,
        CsvImportOptions? options)
    {
        await using var stream = new MemoryStream(bytes);
        var diagnostics = new CsvGeometryDiagnostics();
        var features = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(
            stream, delimiterOverride: null, diagnostics, options, CancellationToken.None))
        {
            features.Add(feature);
        }

        return (features.Single().Attributes["name"] as string, diagnostics);
    }
}
