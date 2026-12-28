// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed partial class GdalThreatModelRound2Tests
{
    [UnitTest]
    public async Task VectorSourceRead_TruncatedFourByteZip_ReturnsCleanFailureWithoutThrowing()
    {
        var truncatedZip = Convert.FromBase64String("UEsDBA==");

        var (result, runner) = await ExecuteZipSourceAsync(truncatedZip, new GdalWorkerOptions());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("Source ZIP archive is invalid or incomplete.");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("a", "a/b.shp")]
    [InlineData("a/", "a")]
    [InlineData("a", "a\\b.shp")]
    [InlineData("A/", "a")]
    [InlineData("a.geojson", "a.geojson")]
    public async Task VectorSourceRead_ConflictingZipPaths_ReturnCleanFailureBeforeOgr(
        string firstName,
        string secondName)
    {
        var zipBytes = CreateZipWithEntries(firstName, secondName);

        var (result, runner) = await ExecuteZipSourceAsync(zipBytes, new GdalWorkerOptions());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("conflicting entry paths");
        runner.Invocations.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("<kml><GroundOverlay><Icon><href>&#x2f;vsicurl/http://169.254.169.254/latest/meta-data/</href></Icon></GroundOverlay></kml>", "/vsicurl")]
    [InlineData("<kml><GroundOverlay><Icon><href>/&#118;sicurl/http://169.254.169.254/latest/meta-data/</href></Icon></GroundOverlay></kml>", "/vsicurl")]
    [InlineData("<gml:FeatureCollection><href>&#x0002F;&#x76;s&#x69;s&#51;/bucket/key.tif</href></gml:FeatureCollection>", "/vsis3")]
    [InlineData("<gml:FeatureCollection><href>&#47;vsigs/bucket/key.tif</href></gml:FeatureCollection>", "/vsigs")]
    [InlineData("<kml><href>/&#x76;siaz/container/key.tif</href></kml>", "/vsiaz")]
    [InlineData("<kml><href>&#x2f;vsihttp/http://example.invalid/a.tif</href></kml>", "/vsihttp")]
    public void Guard_RejectsXmlNumericEntityVsiBypasses(string payload, string expectedMarker)
    {
        GdalUntrustedInputGuard.IsAdmissible(Encoding.UTF8.GetBytes(payload), out var utf8Reason).Should().BeFalse();
        utf8Reason.Should().Contain(expectedMarker);

        GdalUntrustedInputGuard.IsAdmissible(Encoding.Unicode.GetBytes(payload), out var utf16LeReason).Should().BeFalse();
        utf16LeReason.Should().Contain(expectedMarker);

        GdalUntrustedInputGuard.IsAdmissible(Encoding.UTF32.GetBytes(payload), out var utf32LeReason).Should().BeFalse();
        utf32LeReason.Should().Contain(expectedMarker);
    }

    [UnitTheory]
    [InlineData("/vsicurl/http://example.invalid/a.tif", "/vsicurl")]
    [InlineData("/vsis3/bucket/key.tif", "/vsis3")]
    [InlineData("/vsigs/bucket/key.tif", "/vsigs")]
    [InlineData("/vsiaz/container/key.tif", "/vsiaz")]
    [InlineData("/vsihttp/http://example.invalid/a.tif", "/vsihttp")]
    public void Guard_RejectsCoreRemoteVsiPrefixes(string payload, string expectedMarker)
    {
        GdalUntrustedInputGuard.IsAdmissible(Encoding.UTF8.GetBytes(payload), out var reason).Should().BeFalse();
        reason.Should().Contain(expectedMarker);
    }

    [UnitTheory]
    [InlineData("<OGRWFSDataSource><URL>http://169.254.169.254/</URL></OGRWFSDataSource>", "<OGRWFSDataSource")]
    [InlineData("<MRF_META><DataFileName>/etc/passwd</DataFileName></MRF_META>", "<MRF_META")]
    [InlineData("<Capabilities xmlns=\"http://www.opengis.net/wmts/1.0\"></Capabilities>", "<Capabilities")]
    [InlineData("<Capabilities service=\"WMTS\"></Capabilities>", "<Capabilities")]
    public void Guard_RejectsAdditionalIndirectionMarkersAcrossEncodings(string payload, string expectedMarker)
    {
        var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);

        foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, utf32Be })
        {
            GdalUntrustedInputGuard.IsAdmissible(encoding.GetBytes(payload), out var reason)
                .Should().BeFalse($"encoding {encoding.WebName} must reject {expectedMarker}");
            reason.Should().Contain(expectedMarker);
        }
    }

    [UnitTheory]
    [InlineData("<kml><Placemark><name>A &amp; B &#x20; C</name><description>WMTS overview 1/2</description></Placemark></kml>")]
    [InlineData("<Capabilities><Service>Custom</Service></Capabilities>")]
    [InlineData("<CapabilitiesExt service=\"WMTS\"></CapabilitiesExt>")]
    public void Guard_AdmitsBenignXmlWithEntitiesOrUnrelatedCapabilities(string payload)
    {
        GdalUntrustedInputGuard.IsAdmissible(Encoding.UTF8.GetBytes(payload), out var reason).Should().BeTrue(reason);
    }

    [UnitTest]
    public void FileScanner_RejectsUtf32LeAndUtf32BeVrtStraddlingChunkBoundary()
    {
        var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);
        AssertScannerRejectsVrt(Encoding.UTF32, chunkSize: 16);
        AssertScannerRejectsVrt(utf32Be, chunkSize: 16);
    }

    [UnitTest]
    public void FileScanner_RejectsWmtsCapabilitiesSplitAcrossChunks()
    {
        var payload = Encoding.UTF8.GetBytes(
            "<Capabilities version=\"1.0.0\">"
            + new string(' ', 128)
            + "<ows:Title>x</ows:Title>"
            + "xmlns=\"http://www.opengis.net/wmts/1.0\"</Capabilities>");
        var scanner = new GdalUntrustedFileScanner(chunkSize: 32);

        string? refusal = null;
        for (var offset = 0; offset < payload.Length && refusal is null; offset += 32)
        {
            refusal = scanner.FindRefusal(payload.AsSpan(offset, Math.Min(32, payload.Length - offset)));
        }

        refusal.Should().NotBeNull();
        refusal.Should().Contain("<Capabilities");
    }

    [UnitTest]
    public async Task Dispatcher_StagedRasterWithUntrustedMarker_IsRejectedBeforeHandler()
    {
        var tiff = TiffHeaderBuilder.Classic(width: 16, height: 16, bands: 1, bits: 8, littleEndian: true);
        var payload = tiff.Concat(Encoding.UTF8.GetBytes("<MRF_META><DataFileName>/etc/passwd</DataFileName></MRF_META>")).ToArray();

        var (result, calls, workspace) = await ExecuteStagedRasterAsync(payload);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("rejected");
        result.ErrorMessage.Should().Contain("<MRF_META");
        calls.Should().Be(0);
        Directory.Exists(workspace).Should().BeFalse();
    }

    [UnitTest]
    public async Task Dispatcher_StagedRasterWithNonRasterMagic_IsRejectedBeforeHandler()
    {
        var payload = Encoding.UTF8.GetBytes("not-a-valid-tiff-payload");

        var (result, calls, workspace) = await ExecuteStagedRasterAsync(payload);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("rejected");
        result.ErrorMessage.Should().Contain("AllowedRasterInputFormats");
        calls.Should().Be(0);
        Directory.Exists(workspace).Should().BeFalse();
    }

    [UnitTest]
    public async Task Dispatcher_StagedRasterWithEntityEncodedVsiBypass_IsRejectedBeforeHandler()
    {
        var tiff = TiffHeaderBuilder.Classic(width: 16, height: 16, bands: 1, bits: 8, littleEndian: true);
        var payload = tiff.Concat(Encoding.UTF8.GetBytes("<href>&#x2f;vsicurl/http://169.254.169.254/</href>")).ToArray();

        var (result, calls, workspace) = await ExecuteStagedRasterAsync(payload);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("rejected");
        result.ErrorMessage.Should().Contain("/vsicurl");
        calls.Should().Be(0);
        Directory.Exists(workspace).Should().BeFalse();
    }

    private static void AssertScannerRejectsVrt(Encoding encoding, int chunkSize)
    {
        var payload = encoding.GetBytes("   <VRTDataset rasterXSize=\"10\" rasterYSize=\"10\"/>");
        var scanner = new GdalUntrustedFileScanner(chunkSize);

        string? refusal = null;
        for (var offset = 0; offset < payload.Length && refusal is null; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, payload.Length - offset);
            refusal = scanner.FindRefusal(payload.AsSpan(offset, length));
        }

        refusal.Should().NotBeNull();
        refusal.Should().Contain("<VRTDataset");
    }

    private static async Task<(JobExecutionResult Result, int HandlerCalls, string Workspace)> ExecuteStagedRasterAsync(
        byte[] payload)
    {
        var scratchRoot = Path.Join(Path.GetTempPath(), "honua-r2-staged-" + Guid.NewGuid().ToString("N"));
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        const string objectKey = "gp/outputs/job-r2/a1/output/result.tif";
        store.Objects[objectKey] = payload;

        var handler = new CountingProcessExecutor("test.r2.staged");
        var dispatcher = new GdalDispatchJobExecutor(
            [handler],
            NullLogger<GdalDispatchJobExecutor>.Instance,
            store,
            GdalJobFactory.StagingOptions(),
            workerOptions: GdalJobFactory.Options(scratchRoot));
        var job = BuildStagedRasterJob(objectKey, store.StoreReference, payload);
        var workspace = Path.GetFullPath(Path.Join(scratchRoot, job.OperationId));

        try
        {
            var result = await dispatcher.ExecuteAsync(
                job,
                new RecordingJobExecutionContext(job.OperationId),
                CancellationToken.None);
            return (result, handler.Calls, workspace);
        }
        finally
        {
            if (Directory.Exists(scratchRoot))
            {
                Directory.Delete(scratchRoot, recursive: true);
            }
        }
    }

    private static ExecutionJobRecord BuildStagedRasterJob(
        string objectKey,
        string storeReference,
        byte[] payload)
    {
        var checksum = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var descriptor = new StagedArtifactRasterSourceDescriptor
        {
            ArtifactReference = "job-r2:artifact:1",
            Provider = CloudStorageProvider.Local,
            StoreReference = storeReference,
            ObjectKey = objectKey,
            Version = "sha256:" + checksum,
            Content = new RasterContentIdentity
            {
                SizeBytes = payload.Length,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", checksum),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant:test",
                AuthorizationSnapshotReference = "workflow:test:submitter",
            },
            DeclaredDimensions = new RasterSourceDimensions(16, 16, 1, 8),
        };

        var original = GdalJobFactory.Job("test.r2.staged");
        var parameters = new Dictionary<string, string>(original.Spec.Parameters, StringComparer.Ordinal)
        {
            [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(descriptor),
        };
        return original with { Spec = original.Spec with { Parameters = parameters } };
    }

    private sealed class CountingProcessExecutor(string processId) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public IReadOnlySet<string> AcceptedRuntimeProfiles { get; } =
            new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

        public IReadOnlySet<string> ProcessIds { get; } =
            new HashSet<string>(StringComparer.Ordinal) { processId };

        public int Calls { get; private set; }

        public Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(JobExecutionResult.Succeeded());
        }
    }

    private static byte[] CreateZipWithEntries(params string[] entryNames)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in entryNames)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                if (!name.EndsWith('/') && !name.EndsWith('\\'))
                {
                    using var stream = entry.Open();
                    stream.Write([0x01]);
                }
            }
        }

        return ms.ToArray();
    }
}
