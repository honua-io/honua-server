// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class GdalThreatModelRound2Tests
{
    private static readonly GdalWorkerOptions DefaultOptions = new() { MaxArtifactBytes = 512 * 1024 };

    [UnitTest]
    public void TryGetRasterInput_InlineDescriptorWithVrtPayload_IsRejectedByGuard()
    {
        var vrtBytes = Encoding.UTF8.GetBytes("<VRTDataset rasterXSize=\"64\" rasterYSize=\"64\"></VRTDataset>");
        var parameters = BuildInlineRasterParameters(vrtBytes);

        var ok = GdalJobInputReader.TryGetRasterInput(parameters, "source", DefaultOptions, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("rejected");
        error.Should().Contain("VRTDataset");
    }

    [UnitTest]
    public void TryGetRasterInput_InlineDescriptorWithVsiReference_IsRejectedByGuard()
    {
        var payload = Encoding.UTF8.GetBytes("header /vsicurl/http://169.254.169.254/latest/meta-data/");
        var parameters = BuildInlineRasterParameters(payload);

        var ok = GdalJobInputReader.TryGetRasterInput(parameters, "source", DefaultOptions, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("rejected");
        error.Should().Contain("/vsicurl");
    }

    [UnitTest]
    public void TryGetRasterInput_InlineDescriptorWithGeoTiffMagic_IsAdmitted()
    {
        byte[] tiff = [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00];
        var parameters = BuildInlineRasterParameters(tiff);

        var ok = GdalJobInputReader.TryGetRasterInput(parameters, "source", DefaultOptions, out var input, out var error);

        ok.Should().BeTrue(error);
        input.InlineBytes.Should().Equal(tiff);
    }

    [UnitTheory]
    [InlineData("<VRTDataset rasterXSize=\"1\" rasterYSize=\"1\"/>")]
    [InlineData("<OGRVRTDataSource><OGRVRTLayer name=\"x\"/></OGRVRTDataSource>")]
    [InlineData("<GDAL_WMS></GDAL_WMS>")]
    [InlineData("/vsicurl/http://example.invalid/a.tif")]
    [InlineData("/vsis3/bucket/key.tif")]
    public void Guard_RejectsUtf16LeAndUtf16BePayloads(string text)
    {
        var leBytes = Encoding.Unicode.GetBytes(text);
        var beBytes = Encoding.BigEndianUnicode.GetBytes(text);

        GdalUntrustedInputGuard.IsAdmissible(leBytes, out var leReason).Should().BeFalse();
        leReason.Should().NotBeEmpty();

        GdalUntrustedInputGuard.IsAdmissible(beBytes, out var beReason).Should().BeFalse();
        beReason.Should().NotBeEmpty();
    }

    [UnitTheory]
    [InlineData("/vsisparse/spec.xml")]
    [InlineData("/vsiadls/container/object.tif")]
    [InlineData("/vsitgz/archive.tgz/a.shp")]
    [InlineData("/vsizstd/archive.zst")]
    [InlineData("/vsilz4/archive.lz4")]
    [InlineData("/vsistdout")]
    [InlineData("/vsicached//vsis3/bucket/key.tif")]
    [InlineData("/vsicurl_streaming/http://example.invalid/a.tif")]
    public void Guard_RejectsExtendedGdalVsiPrefixes(string payload)
    {
        var ok = GdalUntrustedInputGuard.IsAdmissible(Encoding.UTF8.GetBytes(payload), out var reason);

        ok.Should().BeFalse();
        reason.Should().Contain("/vsi");
    }

    [UnitTest]
    public void FileScanner_RejectsUtf16LeVrtStraddlingChunkBoundary()
        => AssertScannerRejectsUtf16Vrt(Encoding.Unicode);

    [UnitTest]
    public void FileScanner_RejectsUtf16BeVrtStraddlingChunkBoundary()
        => AssertScannerRejectsUtf16Vrt(Encoding.BigEndianUnicode);

    private static void AssertScannerRejectsUtf16Vrt(Encoding encoding)
    {
        var payload = encoding.GetBytes("   <VRTDataset rasterXSize=\"10\" rasterYSize=\"10\"/>");
        var scanner = new GdalUntrustedFileScanner(chunkSize: 16);

        string? refusal = null;
        for (var offset = 0; offset < payload.Length && refusal is null; offset += 16)
        {
            var length = Math.Min(16, payload.Length - offset);
            refusal = scanner.FindRefusal(payload.AsSpan(offset, length));
        }

        refusal.Should().NotBeNull();
        refusal.Should().Contain("<VRTDataset");
    }

    [UnitTest]
    public async Task VectorSourceRead_SpoofedHeaderCompressionRatioBomb_IsRejectedBeforeOgr()
    {
        var zipBytes = CreateSingleEntryZip("data.geojson", new byte[128 * 1024]);
        SpoofCentralDirectoryUncompressedSizeToCompressedSize(zipBytes);

        var (result, runner) = await ExecuteZipSourceAsync(
            zipBytes,
            new GdalWorkerOptions { MaxArchiveCompressionRatio = 25d, MaxArchiveEntryBytes = 10 * 1024 * 1024 });

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("Invalid source inputs:");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task VectorSourceRead_HighCompressionRatioArchive_IsRejectedBeforeOgr()
    {
        var zipBytes = CreateSingleEntryZip("data.geojson", new byte[128 * 1024]);

        var (result, runner) = await ExecuteZipSourceAsync(
            zipBytes,
            new GdalWorkerOptions { MaxArchiveCompressionRatio = 25d, MaxArchiveEntryBytes = 10 * 1024 * 1024 });

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("exceeds maximum compression ratio");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public void CheckCompressionRatio_EnforcesActualExtractedBytesAndRejectsZeroCompressedSize()
    {
        var ratioFailure = GdalVectorSourceReadJobExecutor.CheckCompressionRatio(
            new GdalVectorSourceReadJobExecutor.ZipEntryRatioCheck
            {
                EntryName = "data.geojson",
                UncompressedBytes = 65_536,
                CompressedBytes = 100,
                MaxRatio = 25d,
            });
        ratioFailure.Should().Contain("exceeds maximum compression ratio");

        var zeroCompressedFailure = GdalVectorSourceReadJobExecutor.CheckCompressionRatio(
            new GdalVectorSourceReadJobExecutor.ZipEntryRatioCheck
            {
                EntryName = "data.geojson",
                UncompressedBytes = 16,
                CompressedBytes = 0,
                MaxRatio = 25d,
            });
        zeroCompressedFailure.Should().Contain("invalid compressed size");

        var withinLimit = GdalVectorSourceReadJobExecutor.CheckCompressionRatio(
            new GdalVectorSourceReadJobExecutor.ZipEntryRatioCheck
            {
                EntryName = "data.geojson",
                UncompressedBytes = 2000,
                CompressedBytes = 100,
                MaxRatio = 25d,
            });
        withinLimit.Should().BeNull();
    }

    [UnitTest]
    public async Task VectorSourceRead_UnixSymlinkZipEntry_IsRejectedBeforeOgr()
    {
        var zipBytes = CreateSingleEntryZip("link.geojson", Encoding.UTF8.GetBytes("/etc/passwd"), externalAttributes: 0xA1FF << 16);

        var (result, runner) = await ExecuteZipSourceAsync(zipBytes, new GdalWorkerOptions());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("symbolic link");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task VectorSourceRead_ExceedingMaxArchiveEntries_IsRejectedByDirectoryPrecheck()
    {
        var zipBytes = CreateMultiEntryZip(5);

        var (result, runner) = await ExecuteZipSourceAsync(
            zipBytes,
            new GdalWorkerOptions { MaxArchiveEntries = 3 });

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("maximum of 3 entries");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task VectorSourceRead_SpoofedCompressedSizeExceedingArchive_IsRejectedBeforeOgr()
    {
        var zipBytes = CreateSingleEntryZip("data.geojson", Encoding.UTF8.GetBytes("{\"type\":\"FeatureCollection\",\"features\":[]}"));
        PatchCentralDirectoryField(zipBytes, fieldOffset: 20, value: (uint)(zipBytes.Length + 1024));

        var (result, runner) = await ExecuteZipSourceAsync(zipBytes, new GdalWorkerOptions());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("invalid size");
        runner.Invocations.Should().BeEmpty();
    }

    private static Dictionary<string, string> BuildInlineRasterParameters(byte[] payload)
    {
        var descriptor = new InlineRasterSourceDescriptor
        {
            Version = "inline-v1",
            Payload = payload,
            Content = new RasterContentIdentity
            {
                SizeBytes = payload.Length,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum(
                    "sha256",
                    Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant-a",
                AuthorizationSnapshotReference = "catalog-registration:1",
            },
        };

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(descriptor),
        };
    }

    private static async Task<(JobExecutionResult Result, FakeGdalCommandRunner Runner)> ExecuteZipSourceAsync(
        byte[] zipBytes,
        GdalWorkerOptions options)
    {
        var scratchRoot = Path.Join(Path.GetTempPath(), "honua-r2-gdal-" + Guid.NewGuid().ToString("N"));
        options.ScratchRoot = scratchRoot;
        var runner = new FakeGdalCommandRunner((_, _, _) =>
            throw new InvalidOperationException("ogr2ogr must not run for a rejected archive"));
        var executor = new GdalVectorSourceReadJobExecutor(
            runner,
            new StaticOptionsMonitor<GdalWorkerOptions>(options),
            NullLogger<GdalVectorSourceReadJobExecutor>.Instance);

        var job = GdalJobFactory.Job(
            GdalVectorSourceReadJobExecutor.HandledProcessId,
            ("sourceFormat", "GeoJSON"),
            ("source", Convert.ToBase64String(zipBytes)));
        var context = new RecordingJobExecutionContext(job.OperationId);

        try
        {
            var result = await executor.ExecuteAsync(job, context, CancellationToken.None);
            return (result, runner);
        }
        finally
        {
            if (Directory.Exists(scratchRoot))
            {
                Directory.Delete(scratchRoot, recursive: true);
            }
        }
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;

        public T Get(string? name) => currentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static byte[] CreateSingleEntryZip(string entryName, byte[] content, int externalAttributes = 0)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
            if (externalAttributes != 0)
            {
                entry.ExternalAttributes = externalAttributes;
            }

            using var stream = entry.Open();
            stream.Write(content);
        }

        return ms.ToArray();
    }

    private static byte[] CreateMultiEntryZip(int count)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < count; i++)
            {
                var entry = archive.CreateEntry($"f{i}.geojson", CompressionLevel.Fastest);
                using var stream = entry.Open();
                stream.Write("{\"type\":\"FeatureCollection\",\"features\":[]}"u8);
            }
        }

        return ms.ToArray();
    }

    private static void SpoofCentralDirectoryUncompressedSizeToCompressedSize(byte[] zipBytes)
    {
        var cdOffset = FindCentralDirectoryOffset(zipBytes);
        var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(cdOffset + 20, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(22, 4), compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(cdOffset + 24, 4), compressedSize);
    }

    private static void PatchCentralDirectoryField(byte[] zipBytes, int fieldOffset, uint value)
    {
        var cdOffset = FindCentralDirectoryOffset(zipBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(cdOffset + fieldOffset, 4), value);
    }

    private static int FindCentralDirectoryOffset(byte[] zipBytes)
    {
        for (var i = 0; i <= zipBytes.Length - 46; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i, 4)) == 0x02014B50)
            {
                return i;
            }
        }

        throw new InvalidOperationException("Central directory header not found.");
    }
}
