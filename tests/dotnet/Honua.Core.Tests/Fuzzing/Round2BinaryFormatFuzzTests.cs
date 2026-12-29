// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Fuzzing;

public sealed class Round2BinaryFormatFuzzTests
{
    private static readonly ImportLimits SmallLimits = new()
    {
        MaxVertices = 256,
        MaxRings = 32,
        MaxSingleFeatureBytes = 64 * 1024,
        MaxMemoryBytes = 256 * 1024
    };

    private static readonly Dictionary<string, string> GeoParquetMeta = new(StringComparer.Ordinal) { ["geo"] = "{}" };

    [UnitTest]
    public void GeoParquetThriftAndCrs_SeededAdversarialFuzz_NeverCrashesOrHangs()
    {
        var rng = new Random(20260402);
        var validParquet = BuildMinimalParquetFooter();
        string[] crsSeeds =
        [
            "", "EPSG:4326", "EPSG:3857", "OGC:CRS84", "srid:0", "srid:4326", "srid:-1",
            "projjson:geo", "projjson:", "{\"type\":\"GeographicCRS\"}", "{\"type\":123}",
            "{\"type\":\"GeographicCRS\",\"id\":{\"authority\":\"EPSG\",\"code\":4326}}",
            "EPSG:99999999999", "a:b:c", ":4326", "EPSG:", "NaN:Infinity"
        ];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.ExtendedIterations; i++)
        {
            findings.Iteration = i;
            var parquetBytes = Round2FuzzHelpers.MutateBytes(rng, validParquet, maxRandomLength: 256);
            ProbeParquetFooterAndSchema(parquetBytes, findings);

            var crsInput = i < crsSeeds.Length
                ? crsSeeds[i]
                : Round2FuzzHelpers.MutateString(rng, crsSeeds[rng.Next(crsSeeds.Length)]);
            ProbeGeoParquetCrs(crsInput, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public void FileGdbGeometryAndVarInt_SeededAdversarialFuzz_NeverCrashesOrLeaksNonFinite()
    {
        var rng = new Random(20260403);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var defs = new[]
        {
            new GdbGeometryDef { XOrigin = -400, YOrigin = -400, XYScale = 1e6, ZOrigin = 0, ZScale = 1000, MOrigin = 0, MScale = 1000, HasZ = true, HasM = true },
            new GdbGeometryDef { XOrigin = -400, YOrigin = -400, XYScale = 1e6, HasZ = false, HasM = false },
            new GdbGeometryDef { XOrigin = 1e300, YOrigin = -1e300, XYScale = 1e-10, ZOrigin = 0, ZScale = 1e-10, HasZ = true, HasM = false }
        };
        byte[][] baselines =
        [
            [1, 10, 20], [9, 10, 20, 5], [11, 10, 20, 5, 2],
            [3, 2, 1, 0, 0, 10, 10, 1, 1, 2, 2],
            [5, 4, 1, 0, 0, 10, 10, 0, 0, 10, 0, 0, 10, 74, 74],
            [5, 4, 2, 0, 0, 10, 10, 4, 0, 0, 10, 0, 0, 10, 74, 74],
            [8, 2, 0, 0, 10, 10, 1, 1, 2, 2], [51, 0, 0, 0, 0], [52, 10, 20]
        ];
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.TargetIterations; i++)
        {
            findings.Iteration = i;
            var blob = Round2FuzzHelpers.MutateBytes(rng, baselines[i % baselines.Length], maxRandomLength: 192);
            var reader = new GdbGeometryReader(factory, defs[i % defs.Length], SmallLimits);
            ProbeFileGdb(reader, blob, findings);
        }

        findings.AssertEmpty();
    }

    [UnitTest]
    public void PMTilesDirectoryAndDecompress_SeededAdversarialFuzz_NeverCrashesOrBlowsUp()
    {
        var rng = new Random(20260404);
        var validDir = PMTilesDirectory.SerializeEntries(
        [
            new PMTilesEntry(0, 0, 64, 1),
            new PMTilesEntry(1, 64, 128, 2),
            new PMTilesEntry(10, 512, 32, 0)
        ]);
        var validGzip = CompressGzip(validDir);
        var findings = new Round2FuzzFindings();

        for (var i = 0; i < Round2FuzzHelpers.TargetIterations; i++)
        {
            findings.Iteration = i;
            ProbePMTilesDirectory(Round2FuzzHelpers.MutateBytes(rng, validDir, maxRandomLength: 192), findings);
            ProbePMTilesDecompress(Round2FuzzHelpers.MutateBytes(rng, validGzip, maxRandomLength: 192), findings);
        }

        findings.AssertEmpty();
    }

    private static void ProbeParquetFooterAndSchema(byte[] bytes, Round2FuzzFindings findings)
    {
        ProbeInvalidDataTarget("ThriftCompactStruct", findings, () => _ = ThriftCompactStruct.Read(bytes));
        ProbeInvalidDataTarget("ParquetFooter", findings, () =>
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var (meta, _) = ParquetFooter.Read(ms);
            foreach (var rg in ParquetFooter.RowGroups(meta))
            {
                _ = ParquetFooter.Columns(rg);
            }
        });
        ProbeInvalidDataTarget("ParquetGeoSchema", findings, () =>
        {
            using var ms = new MemoryStream(bytes, writable: false);
            _ = ParquetGeospatialSchemaReader.Read(ms);
        });
        ProbeInvalidDataTarget("ParquetNetCompat", findings, () =>
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var (annotated, physical) = ParquetNetCompatibleFooter.CreateAnnotatedAndPhysicalStreams(ms);
            annotated.Dispose();
            physical.Dispose();
        });
    }

    private static void ProbeInvalidDataTarget(string target, Round2FuzzFindings findings, Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException ex)
        {
            findings.CheckNoMaskedBug(target, ex);
        }
        catch (Exception ex)
        {
            findings.Record($"{target}:{ex.GetType().Name}:{ex.TargetSite?.Name}", ex.Message);
        }
    }

    private static void ProbeGeoParquetCrs(string crs, Round2FuzzFindings findings)
    {
        try
        {
            _ = GeoParquetCrsResolver.ResolveParquetCrs(crs, GeoParquetMeta);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            findings.CheckNoMaskedBug("GeoParquetCrs", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"GeoParquetCrs:{ex.GetType().Name}:{ex.TargetSite?.Name}", $"{crs} -> {ex.Message}");
        }
    }

    private static void ProbeFileGdb(GdbGeometryReader reader, byte[] blob, Round2FuzzFindings findings)
    {
        ProbeGdbVarInts(blob, findings);
        try
        {
            var geom = reader.ReadGeometry(blob);
            findings.CheckFiniteGeometry("GdbGeometry", geom);
        }
        catch (Exception ex) when (ex is UnreadableGeometryException or NotSupportedException or InvalidDataException)
        {
            findings.CheckNoMaskedBug("GdbGeometry", ex);
        }
        catch (Exception ex)
        {
            findings.Record($"GdbGeometry:{ex.GetType().Name}:{ex.TargetSite?.Name}", ex.Message);
        }
    }

    private static void ProbeGdbVarInts(byte[] blob, Round2FuzzFindings findings)
    {
        ProbeInvalidDataTarget("GdbVarUInt", findings, () =>
        {
            var offset = 0;
            _ = GdbVarInt.ReadVarUInt(blob, ref offset);
        });
        ProbeInvalidDataTarget("GdbVarInt", findings, () =>
        {
            var offset = 0;
            _ = GdbVarInt.ReadVarInt(blob, ref offset);
        });
    }

    private static void ProbePMTilesDirectory(byte[] bytes, Round2FuzzFindings findings)
    {
        ProbeInvalidDataTarget("PMTilesDir", findings, () =>
        {
            var entries = PMTilesDirectory.DeserializeEntries(bytes);
            if (entries.Length > bytes.Length / 4)
            {
                findings.Record("PMTilesDir:entry-blowup", $"len={entries.Length}");
            }
        });
    }

    private static void ProbePMTilesDecompress(byte[] bytes, Round2FuzzFindings findings)
        => ProbeInvalidDataTarget(
            "PMTilesDecompress",
            findings,
            () => _ = PMTilesDirectory.Decompress(bytes, PMTilesCompression.Gzip, maxDecompressedBytes: 4096));

    private static byte[] BuildMinimalParquetFooter()
    {
        var schemaRoot = new ThriftCompactStruct();
        schemaRoot.SetString(4, "schema");
        schemaRoot.SetI32(5, 1);
        var geomCol = new ThriftCompactStruct();
        geomCol.SetI32(1, ParquetGeospatialSchemaReader.ByteArrayPhysicalType);
        geomCol.SetString(4, "geom");
        geomCol.SetStruct(10, ThriftCompactStruct.EmptyUnion(17));
        var meta = new ThriftCompactStruct();
        meta.SetI32(1, 2);
        var body = meta.ToArray();
        var result = new byte[4 + body.Length + 8];
        "PAR1"u8.CopyTo(result);
        body.CopyTo(result, 4);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4 + body.Length, 4), body.Length);
        "PAR1"u8.CopyTo(result.AsSpan(4 + body.Length + 4, 4));
        return result;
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
