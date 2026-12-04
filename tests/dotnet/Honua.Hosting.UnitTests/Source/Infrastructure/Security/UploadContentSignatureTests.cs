// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Security;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class UploadContentSignatureTests
{
    [UnitTheory]
    [SecurityTest]
    [InlineData("data.csv", "MZ_code,lon,lat\nA,-157.8,21.3\n")]
    [InlineData("data.csv", "Dim ension,lon,lat\nA,-157.8,21.3\n")]
    [InlineData("data.csv", "#!/region,lon,lat\nA,-157.8,21.3\n")]
    [InlineData("data.csv", "@echo,lon,lat\nA,-157.8,21.3\n")]
    [InlineData("notes.txt", "Dim the lights before the survey.\n")]
    public async Task ValidateFileAsync_TextFormatStartingLikeASignature_AcceptsFile(string fileName, string content)
    {
        var result = await ValidateAsync(fileName, Encoding.UTF8.GetBytes(content));

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("data.csv")]
    [InlineData("setup.geojson")]
    [InlineData("archive.zip")]
    [InlineData("layer.gpkg")]
    public async Task ValidateFileAsync_PortableExecutable_RejectsFile(string fileName)
    {
        var result = await ValidateAsync(fileName, PortableExecutable());

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be(UploadContentSignature.MaliciousSignatureMessage);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("archive.zip")]
    [InlineData("layer.gpkg")]
    [InlineData("data.csv")]
    public async Task ValidateFileAsync_PortableExecutableWithHeaderBeyondInspectedPrefix_RejectsFile(string fileName)
    {
        const int peHeaderOffset = 0x9000;
        var image = new byte[peHeaderOffset + 1024];
        "MZ"u8.CopyTo(image);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), peHeaderOffset);
        "PE\0\0"u8.CopyTo(image.AsSpan(peHeaderOffset));

        var result = await ValidateAsync(fileName, image);

        result.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("tool.gpkg")]
    [InlineData("data.csv")]
    public async Task ValidateFileAsync_ElfExecutable_RejectsFile(string fileName)
    {
        var elf = new byte[2048];
        "\u007FELF"u8.CopyTo(elf);

        var result = await ValidateAsync(fileName, elf);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be(UploadContentSignature.MaliciousSignatureMessage);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileAsync_BinaryContentNamedAsTextFormat_RejectsFile()
    {
        var dosStub = new byte[2048];
        "MZ"u8.CopyTo(dosStub);

        var result = await ValidateAsync("setup.geojson", dosStub);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be(UploadContentSignature.NotTextMessage);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileAsync_ScriptSignatureInBinaryFormat_RejectsFile()
    {
        var result = await ValidateAsync("archive.zip", Encoding.ASCII.GetBytes("#!/bin/sh\nexit 0\n"));

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be(UploadContentSignature.MaliciousSignatureMessage);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("utf-16", true)]
    [InlineData("utf-16BE", true)]
    [InlineData("utf-16", false)]
    [InlineData("utf-16BE", false)]
    [InlineData("utf-32BE", true)]
    [InlineData("utf-32", true)]
    public async Task ValidateFileAsync_UnicodeText_AcceptsFile(string encodingName, bool withByteOrderMark)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        var text = encoding.GetBytes("name,lon,lat\nA,-157.8,21.3\n");
        var content = withByteOrderMark ? encoding.GetPreamble().Concat(text).ToArray() : text;

        var result = await ValidateAsync("data.csv", content);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    internal static byte[] PortableExecutable()
    {
        const int peHeaderOffset = 0x80;
        var image = new byte[2048];
        "MZ"u8.CopyTo(image);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), peHeaderOffset);
        "PE\0\0"u8.CopyTo(image.AsSpan(peHeaderOffset));
        return image;
    }

    private static Task<FileValidationResult> ValidateAsync(string fileName, byte[] content)
        => FileUploadSecurity.ValidateFileContentAsync(
            fileName,
            "application/octet-stream",
            content.Length,
            () => new MemoryStream(content),
            maxScanSizeBytes: null);
}
