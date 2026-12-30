// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Dbf.Fields;
using NetTopologySuite.IO.Esri.Shapefiles.Writers;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileTextEncodingPreviewTests
{
    private const int LanguageDriverOffset = 29;
    private static readonly byte[] _penaWindows1252 = [0x50, 0x65, 0xF1, 0x61];
    private static readonly byte[] _tokyoShiftJis = [0x93, 0x8C, 0x8B, 0x9E];
    private static readonly byte[] _penaUtf8 = [0x50, 0x65, 0xC3, 0xB1, 0x61];

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("1252", null)]
    [InlineData("ANSI 1252", (byte)0x57)]
    [InlineData("windows-1252", null)]
    [InlineData(null, (byte)0x57)]
    [InlineData(null, (byte)0x03)]
    public async Task PreviewFileAsync_Windows1252Text_DecodesDeclaredEncoding(string? cpg, byte? languageDriverId)
    {
        var fixture = new ShapefileFixture("places", _penaWindows1252) { Cpg = cpg, LanguageDriverId = languageDriverId };

        var name = await PreviewNameAsync(fixture);

        name.Should().Be("Peña");
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("SHIFT_JIS", null)]
    [InlineData("932", null)]
    [InlineData(null, (byte)0x13)]
    public async Task PreviewFileAsync_ShiftJisText_DecodesDeclaredEncoding(string? cpg, byte? languageDriverId)
    {
        var fixture = new ShapefileFixture("places", _tokyoShiftJis) { Cpg = cpg, LanguageDriverId = languageDriverId };

        var name = await PreviewNameAsync(fixture);

        name.Should().Be("東京");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_CpgSavedWithByteOrderMark_ReadsTheDeclaredEncoding()
    {
        var fixture = new ShapefileFixture("places", _penaUtf8) { Cpg = "\uFEFFUTF-8\r\n" };

        var name = await PreviewNameAsync(fixture);

        name.Should().Be("Peña");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_UndeclaredValidUtf8_ReadsUtf8WithoutWarning()
    {
        await using var zip = await ShapefileFixture.ZipAsync(new ShapefileFixture("places", _penaUtf8));

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");

        NameOf(preview).Should().Be("Peña");
        preview.Warnings.Should().BeEmpty();
    }

    public static TheoryData<CutUtf8Case> CutUtf8Cases => new()
    {
        new CutUtf8Case(null, [0x63, 0x61, 0x66, 0xC3], "caf") { FieldWidth = 4 },
        new CutUtf8Case("UTF-8", [0x63, 0x61, 0x66, 0xC3], "caf") { FieldWidth = 4 },
        new CutUtf8Case("UTF-8", [0xE6, 0x97, 0xA5, 0xE6, 0x9C], "日") { FieldWidth = 5 },
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(CutUtf8Cases))]
    public async Task PreviewFileAsync_Utf8CharacterCutAtFieldWidth_KeepsUtf8AndDropsIncompleteCharacter(CutUtf8Case testCase)
    {
        var fixture = new ShapefileFixture("places", testCase.NameBytes) { Cpg = testCase.Cpg, FieldWidth = testCase.FieldWidth };
        await using var zip = await ShapefileFixture.ZipAsync(fixture);

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");

        NameOf(preview).Should().Be(testCase.Expected);
        preview.Warnings.Should().BeEmpty();
    }

    public sealed record CutUtf8Case(string? Cpg, byte[] NameBytes, string Expected)
    {
        public required int FieldWidth { get; init; }
    }

    public static TheoryData<CutUtf8Case> CutMultibyteCases => new()
    {
        new CutUtf8Case("932", [0x93, 0x8C, 0x8B], "東") { FieldWidth = 3 },
        new CutUtf8Case("936", [0xD6, 0xD0, 0xCE], "中") { FieldWidth = 3 },
        new CutUtf8Case("949", [0xC7, 0xD1, 0xB1], "한") { FieldWidth = 3 },
        new CutUtf8Case("950", [0xA5, 0x78, 0xA5], "台") { FieldWidth = 3 },
    };

    [UnitTheory]
    [Operation(Operations.Import)]
    [MemberData(nameof(CutMultibyteCases))]
    public async Task PreviewFileAsync_DoubleByteCharacterCutAtFieldWidth_KeepsDeclaredEncodingWithoutWarning(CutUtf8Case testCase)
    {
        var fixture = new ShapefileFixture("places", testCase.NameBytes) { Cpg = testCase.Cpg, FieldWidth = testCase.FieldWidth };
        await using var zip = await ShapefileFixture.ZipAsync(fixture);

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");

        NameOf(preview).Should().Be(testCase.Expected);
        preview.Warnings.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_UndeclaredInvalidUtf8_FallsBackToWindows1252AndWarns()
    {
        await using var zip = await ShapefileFixture.ZipAsync(new ShapefileFixture("places", _penaWindows1252));

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");

        NameOf(preview).Should().Be("Peña");
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("windows-1252").And.Contain(".cpg");
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("UTF-8", null)]
    [InlineData(null, (byte)0x4D)]
    [InlineData("US-ASCII", null)]
    public async Task PreviewFileAsync_DeclaredEncodingTheTextDoesNotMatch_ReadsWindows1252AndWarns(string? cpg, byte? languageDriverId)
    {
        var fixture = new ShapefileFixture("places", [0x4E, 0x69, 0xF1]) { Cpg = cpg, LanguageDriverId = languageDriverId };
        await using var zip = await ShapefileFixture.ZipAsync(fixture);

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");

        NameOf(preview).Should().Be("Niñ");
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("declares the text encoding").And.Contain("windows-1252");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_UnknownCpgEncoding_FailsNamingTheDeclaredEncoding()
    {
        var fixture = new ShapefileFixture("places", _penaWindows1252) { Cpg = "KLINGON-7" };

        var act = () => PreviewNameAsync(fixture);

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*KLINGON-7*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_UnknownLanguageDriver_FailsAskingForACpgFile()
    {
        var fixture = new ShapefileFixture("places", _penaWindows1252) { LanguageDriverId = 0xF0 };

        var act = () => PreviewNameAsync(fixture);

        (await act.Should().ThrowAsync<InvalidDataException>()).WithMessage("*0xF0*.cpg*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_ZipWithSeveralShapefiles_FailsListingTheDatasets()
    {
        await using var zip = await ShapefileFixture.ZipAsync(
            new ShapefileFixture("parcels", "A"u8.ToArray()) { Cpg = "UTF-8" },
            new ShapefileFixture("roads", "B"u8.ToArray()) { Cpg = "UTF-8" });

        var act = () => PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "county.zip");

        (await act.Should().ThrowAsync<InvalidDataException>())
            .WithMessage("*2 shapefiles*parcels*roads*sourceLayer*");
    }

    private static async Task<string?> PreviewNameAsync(ShapefileFixture fixture)
    {
        await using var zip = await ShapefileFixture.ZipAsync(fixture);
        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "places.zip");
        return NameOf(preview);
    }

    private static string? NameOf(FilePreview preview)
    {
        var key = preview.SampleProperties.Keys.Single(k => k.Equals("NAME", StringComparison.OrdinalIgnoreCase));
        return preview.SampleProperties[key]?.ToString();
    }

    internal sealed record ShapefileFixture(string BaseName, byte[] NameBytes)
    {
        public string? Cpg { get; init; }

        public byte? LanguageDriverId { get; init; }

        public int FieldWidth { get; init; } = 20;

        public static async Task<MemoryStream> ZipAsync(params ShapefileFixture[] fixtures)
        {
            var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var fixture in fixtures)
                {
                    foreach (var (fileName, bytes) in await fixture.BuildFilesAsync())
                    {
                        await using var entryStream = archive.CreateEntry(fileName).Open();
                        await entryStream.WriteAsync(bytes);
                    }
                }
            }

            zip.Position = 0;
            return zip;
        }

        private async Task<List<(string FileName, byte[] Bytes)>> BuildFilesAsync()
        {
            var directory = Directory.CreateTempSubdirectory("shapefile-encoding-").FullName;
            try
            {
                WriteShapefile(Path.Join(directory, BaseName + ".shp"));
                var dbfPath = Path.Join(directory, BaseName + ".dbf");
                await File.WriteAllBytesAsync(dbfPath, PatchDbf(await File.ReadAllBytesAsync(dbfPath)));
                File.Delete(Path.Join(directory, BaseName + ".cpg"));
                if (Cpg is not null)
                {
                    await File.WriteAllTextAsync(Path.Join(directory, BaseName + ".cpg"), Cpg, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }

                var files = new List<(string, byte[])>();
                foreach (var file in Directory.GetFiles(directory))
                {
                    files.Add((Path.GetFileName(file), await File.ReadAllBytesAsync(file)));
                }

                return files;
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private void WriteShapefile(string shpPath)
        {
            var options = new ShapefileWriterOptions(ShapeType.Point, new DbfCharacterField("NAME", FieldWidth))
            {
                Encoding = Encoding.UTF8
            };
            using var writer = Shapefile.OpenWrite(shpPath, options);
            writer.Geometry = new Point(-157.8, 21.3);
            writer.Fields["NAME"].Value = new string('#', NameBytes.Length);
            writer.Write();
        }

        private byte[] PatchDbf(byte[] dbf)
        {
            var placeholder = Enumerable.Repeat((byte)'#', NameBytes.Length).ToArray();
            var index = dbf.AsSpan().IndexOf(placeholder);
            NameBytes.CopyTo(dbf, index);
            dbf[LanguageDriverOffset] = LanguageDriverId ?? 0;
            return dbf;
        }
    }
}
