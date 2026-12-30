// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Fuzzing;

public sealed class GeospatialBinaryFormatFuzzTests
{
    private const int Iterations = 10_000;
    private const int TrailerBytes = 8;
    private static readonly FuzzTarget Footer = new("ParquetFooter", typeof(InvalidDataException));
    private static readonly FuzzTarget GeospatialSchema = new("ParquetGeospatialSchema", typeof(InvalidDataException));
    private static readonly FuzzTarget RewrittenFooter = new("ParquetRewrittenFooter", typeof(InvalidDataException));
    private static readonly FuzzTarget Crs = new("GeoParquetCrs", typeof(InvalidDataException), typeof(NotSupportedException));
    private static readonly FuzzTarget VarUInt = new("GdbVarUInt", typeof(InvalidDataException));
    private static readonly FuzzTarget VarInt = new("GdbVarInt", typeof(InvalidDataException));
    private static readonly FuzzTarget Decompress = new("PMTilesDecompress", typeof(InvalidDataException));
    private static readonly FuzzTarget GdbGeometry = new(
        "GdbGeometry", typeof(UnreadableGeometryException), typeof(NotSupportedException), typeof(InvalidDataException));

    private static readonly ImportLimits SmallLimits = new()
    {
        MaxVertices = 256,
        MaxRings = 32,
        MaxSingleFeatureBytes = 64 * 1024,
        MaxMemoryBytes = 256 * 1024
    };

    private static readonly Dictionary<string, string> GeoParquetMeta = new(StringComparer.Ordinal) { ["geo"] = "{}" };

    private static readonly string[] CrsSeeds =
    [
        "", "EPSG:4326", "EPSG:3857", "OGC:CRS84", "srid:0", "srid:4326", "srid:-1",
        "projjson:geo", "projjson:", "{\"type\":\"GeographicCRS\"}", "{\"type\":123}",
        "{\"type\":\"GeographicCRS\",\"id\":{\"authority\":\"EPSG\",\"code\":4326}}",
        "EPSG:99999999999", "a:b:c", ":4326", "EPSG:", "NaN:Infinity"
    ];

    private static readonly GdbGeometryDef[] GdbDefinitions =
    [
        new GdbGeometryDef { XOrigin = -400, YOrigin = -400, XYScale = 1e6, ZOrigin = 0, ZScale = 1000, MOrigin = 0, MScale = 1000, HasZ = true, HasM = true },
        new GdbGeometryDef { XOrigin = -400, YOrigin = -400, XYScale = 1e6, HasZ = false, HasM = false },
        new GdbGeometryDef { XOrigin = 1e300, YOrigin = -1e300, XYScale = 1e-10, ZOrigin = 0, ZScale = 1e-10, HasZ = true, HasM = false }
    ];

    private static readonly byte[][] GdbGeometries =
    [
        [1, 10, 20], [9, 10, 20, 5], [11, 10, 20, 5, 2],
        [3, 2, 1, 0, 0, 10, 10, 1, 1, 2, 2],
        [5, 4, 1, 0, 0, 10, 10, 0, 0, 10, 0, 0, 10, 74, 74],
        [5, 4, 2, 0, 0, 10, 10, 4, 0, 0, 10, 0, 0, 10, 74, 74],
        [8, 2, 0, 0, 10, 10, 1, 1, 2, 2], [51, 0, 0, 0, 0], [52, 10, 20]
    ];

    [UnitTest]
    public async Task ParquetFooterReaders_ChangedFooterOfAGeospatialFile_ReadOrRefuseIt()
    {
        using var source = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync();
        var footer = FooterOf(source.ToArray());
        ReadGeometryColumns(WithFooter(footer)).Should().ContainSingle().Which.Name.Should().Be("geometry");
        var random = new Random(20260402);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i => CheckFooter(findings, FuzzMutator.NextBytes(random, footer, i)));

        findings.AssertEmpty();
    }

    [UnitTheory]
    [InlineData("schema elements are numbers", new byte[] { 0x29, 0x15, 0x02, 0x29, 0x0C, 0x00 })]
    [InlineData("row groups are numbers", new byte[] { 0x29, 0x0C, 0x29, 0x15, 0x02, 0x00 })]
    [InlineData("column chunks are numbers", new byte[] { 0x29, 0x0C, 0x29, 0x1C, 0x19, 0x15, 0x02, 0x00, 0x00 })]
    public void ParquetNetCompatibleFooter_ListWithNumbersInsteadOfStructs_IsRefusedAsInvalidData(string problem, byte[] footer)
    {
        var act = () => RewriteFooter(WithFooter(footer));

        act.Should().Throw<InvalidDataException>(problem);
    }

    [UnitTest]
    public void GeoParquetCrsResolver_ChangedIdentifiers_AreResolvedOrRefused()
    {
        string[] tokens = ["NaN", "Infinity", "1e400", "2147483648", "null", "\"\"", "srid:", "projjson:", "EPSG:"];
        var mutator = new FuzzMutator(new Random(20260408), tokens, "{}[]\"':, 0123456789+-.eE\0\ufffd");
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var crs = mutator.Next(CrsSeeds, i);
            findings.Check(Crs, crs, () => GeoParquetCrsResolver.ResolveParquetCrs(crs, GeoParquetMeta) is not null);
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    public void FileGdbGeometryReader_ChangedGeometries_AreReadOrRefusedWithoutNonFiniteCoordinates()
    {
        var random = new Random(20260403);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var geometry = GdbGeometries[i % GdbGeometries.Length];
            var blob = FuzzMutator.NextBytes(random, geometry, i / GdbGeometries.Length);
            CheckGdbNumbers(findings, blob);
            var reader = new GdbGeometryReader(factory, GdbDefinitions[i % GdbDefinitions.Length], SmallLimits);
            findings.Check(GdbGeometry, Convert.ToHexString(blob), () =>
            {
                var read = reader.ReadGeometry(blob);
                findings.CheckFiniteGeometry("GdbGeometry", read);
                return read is not null;
            });
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    public void PMTilesDirectoryDecompress_ChangedGzipData_IsReadOrRefusedWithinItsLimit()
    {
        const int limit = 4096;
        var gzip = CompressGzip(PMTilesDirectory.SerializeEntries([new PMTilesEntry(0, 0, 64, 1), new PMTilesEntry(10, 512, 32, 0)]));
        var random = new Random(20260404);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var bytes = FuzzMutator.NextBytes(random, gzip, i);
            findings.Check(Decompress, Convert.ToHexString(bytes), () =>
            {
                var length = PMTilesDirectory.Decompress(bytes, PMTilesCompression.Gzip, maxDecompressedBytes: limit).Length;
                if (length > limit)
                {
                    findings.Record("PMTilesDecompress:over-limit", $"{length} bytes");
                }

                return length > 0;
            });
        });

        findings.AssertEmpty();
    }

    private static void CheckFooter(FuzzFindings findings, byte[] footer)
    {
        var file = WithFooter(footer);
        var input = Convert.ToHexString(footer);
        findings.Check(Footer, input, () =>
        {
            using var stream = new MemoryStream(file, writable: false);
            var (metadata, _) = ParquetFooter.Read(stream);
            return ParquetFooter.RowGroups(metadata).Sum(rowGroup => ParquetFooter.Columns(rowGroup).Count) > 0;
        });
        findings.Check(GeospatialSchema, input, () => ReadGeometryColumns(file).Count > 0);
        findings.Check(RewrittenFooter, input, () =>
        {
            RewriteFooter(file);
            return true;
        });
    }

    private static void CheckGdbNumbers(FuzzFindings findings, byte[] blob)
    {
        var input = Convert.ToHexString(blob);
        findings.Check(VarUInt, input, () =>
        {
            var offset = 0;
            _ = GdbVarInt.ReadVarUInt(blob, ref offset);
            return offset > 0;
        });
        findings.Check(VarInt, input, () =>
        {
            var offset = 0;
            _ = GdbVarInt.ReadVarInt(blob, ref offset);
            return offset > 0;
        });
    }

    private static IReadOnlyList<ParquetGeospatialColumn> ReadGeometryColumns(byte[] file)
    {
        using var stream = new MemoryStream(file, writable: false);
        return ParquetGeospatialSchemaReader.Read(stream);
    }

    private static void RewriteFooter(byte[] file)
    {
        using var stream = new MemoryStream(file, writable: false);
        var (annotated, physical) = ParquetNetCompatibleFooter.CreateAnnotatedAndPhysicalStreams(stream);
        annotated.Dispose();
        physical.Dispose();
    }

    private static byte[] FooterOf(byte[] file)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - TrailerBytes));
        return file[^(length + TrailerBytes)..^TrailerBytes];
    }

    private static byte[] WithFooter(byte[] footer)
    {
        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, footer.Length);
        return [.. "PAR1"u8, .. footer, .. length, .. "PAR1"u8];
    }

    private static byte[] CompressGzip(byte[] input)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(input);
        }

        return output.ToArray();
    }
}
