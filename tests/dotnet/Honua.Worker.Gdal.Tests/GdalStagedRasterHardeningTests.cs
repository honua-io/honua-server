// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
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

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalStagedRasterHardeningTests
{
    private const string ScratchSuite = "honua-gdal-staged-hardening";

    private readonly record struct IfdEntrySpec
    {
        public required ushort Tag { get; init; }

        public required ushort Type { get; init; }

        public required uint Count { get; init; }

        public required uint ValueOrOffset { get; init; }
    }

    private readonly record struct LargeTiffSpec(uint Width, uint Height, ushort[] BitsPerSample);

    [UnitTest]
    public async Task Dispatcher_MultipleStagedSourcesExceedingAggregateCap_FailsBeforeHandler()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var tiffA = PadValidTiff(16, 16, 800);
        var tiffB = PadValidTiff(16, 16, 800);
        store.Objects["gp/a.tif"] = tiffA;
        store.Objects["gp/b.tif"] = tiffB;

        var handler = new CountingExecutor("test.staged-cap");
        var options = GdalJobFactory.Options(scratch);
        options.CurrentValue.MaxStagedArtifactBytes = 1024;
        var dispatcher = CreateDispatcher(options, store, handler);
        var job = BuildJobWithSources(
            "test.staged-cap",
            ("a", MakeStagedDescriptor("gp/a.tif", tiffA, new RasterSourceDimensions(16, 16, 1, 8))),
            ("b", MakeStagedDescriptor("gp/b.tif", tiffB, new RasterSourceDimensions(16, 16, 1, 8))));

        try
        {
            var result = await dispatcher.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("aggregate MaxStagedArtifactBytes=1024");
            handler.Calls.Should().Be(0);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Dispatcher_StagedSourceSpoofingDeclaredDimensions_FailsHeaderVerification()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var actualTiff = TiffHeaderBuilder.Classic(64, 64, bands: 1, bits: 8);
        store.Objects["gp/spoof.tif"] = actualTiff;

        var handler = new CountingExecutor("test.staged-spoof");
        var dispatcher = CreateDispatcher(GdalJobFactory.Options(scratch), store, handler);
        var job = BuildJobWithSources(
            "test.staged-spoof",
            ("source", MakeStagedDescriptor("gp/spoof.tif", actualTiff, new RasterSourceDimensions(16, 16, 1, 8))));

        try
        {
            var result = await dispatcher.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("do not match declared dimensions");
            handler.Calls.Should().Be(0);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Dispatcher_StagedSourceWithNonRasterOrVrtPayload_FailsBeforeHandler()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var vrtBytes = Encoding.UTF8.GetBytes("<VRTDataset rasterXSize=\"16\" rasterYSize=\"16\"><VRTRasterBand/></VRTDataset>");
        store.Objects["gp/evil.tif"] = vrtBytes;

        var handler = new CountingExecutor("test.staged-vrt");
        var dispatcher = CreateDispatcher(GdalJobFactory.Options(scratch), store, handler);
        var job = BuildJobWithSources(
            "test.staged-vrt",
            ("source", MakeStagedDescriptor("gp/evil.tif", vrtBytes, new RasterSourceDimensions(16, 16, 1, 8))));

        try
        {
            var result = await dispatcher.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("<VRTDataset");
            handler.Calls.Should().Be(0);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public async Task Dispatcher_StagedSourceExceedingRasterDimensionLimits_FailsHeaderVerification()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var bombTiff = TiffHeaderBuilder.Classic(200_000, 16, bands: 1, bits: 8);
        store.Objects["gp/bomb.tif"] = bombTiff;

        var handler = new CountingExecutor("test.staged-bomb");
        var dispatcher = CreateDispatcher(GdalJobFactory.Options(scratch), store, handler);
        var job = BuildJobWithSources(
            "test.staged-bomb",
            ("source", MakeStagedDescriptor("gp/bomb.tif", bombTiff, new RasterSourceDimensions(200_000, 16, 1, 8))));

        try
        {
            var result = await dispatcher.ExecuteAsync(job, new RecordingJobExecutionContext(job.OperationId), default);
            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("MaxRasterWidth");
            handler.Calls.Should().Be(0);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public void FileHeaderGuard_LargeTiffWithTrailingIfdAndOutOfLineBitsPerSample_ParsesBoundedly()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            Directory.CreateDirectory(scratch);
            var path = Path.Join(scratch, "large-trailing-ifd.tif");
            WriteLargeTrailingIfdTiff(path, new LargeTiffSpec(512, 256, [16, 16, 16]));

            var admission = GdalRasterFileHeaderGuard.AdmitStagedFile(
                new StagedHeaderCheckRequest
                {
                    FilePath = path,
                    DeclaredDimensions = new RasterSourceDimensions(512, 256, 3, 16),
                    Options = new GdalWorkerOptions(),
                });

            admission.IsAdmitted.Should().BeTrue(admission.Error);
            admission.Dimensions.Width.Should().Be(512);
            admission.Dimensions.Height.Should().Be(256);
            admission.Dimensions.Bands.Should().Be(3);
            admission.Dimensions.BitsPerSample.Should().Be(16);
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    [UnitTest]
    public void JobInputReader_TryAdmit_LocalHydratedFile_RejectsMalformedHeader()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        try
        {
            Directory.CreateDirectory(scratch);
            var badPath = Path.Join(scratch, "not-a-tiff.tif");
            File.WriteAllText(badPath, "plain text pretending to be a GeoTIFF");

            var descriptor = MakeStagedDescriptor("gp/fake.tif", File.ReadAllBytes(badPath), new RasterSourceDimensions(16, 16, 1, 8));
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(descriptor),
                [GdalWorkerParameterKeys.HydratedStagedSourcePrefix + "source"] = badPath,
            };

            GdalJobInputReader.TryGetRasterInput(parameters, "source", new GdalWorkerOptions(), out var input, out var parseError)
                .Should().BeTrue(parseError);
            input.TryAdmit(new GdalWorkerOptions(), out var admissionError).Should().BeFalse();
            admissionError.Should().Contain("AllowedRasterInputFormats");
        }
        finally
        {
            CleanupScratch(scratch);
        }
    }

    private static GdalDispatchJobExecutor CreateDispatcher(
        Microsoft.Extensions.Options.IOptionsMonitor<GdalWorkerOptions> options,
        GdalArtifactPublisherTests.InMemoryOutputObjectStore store,
        CountingExecutor handler)
        => new(
            [handler],
            NullLogger<GdalDispatchJobExecutor>.Instance,
            store,
            GdalJobFactory.StagingOptions(),
            workerOptions: options);

    private static byte[] PadValidTiff(long width, long height, int totalBytes)
    {
        var header = TiffHeaderBuilder.Classic(width, height, bands: 1, bits: 8);
        var bytes = new byte[Math.Max(totalBytes, header.Length)];
        Buffer.BlockCopy(header, 0, bytes, 0, header.Length);
        return bytes;
    }

    private static void WriteLargeTrailingIfdTiff(string path, LargeTiffSpec spec)
    {
        const int paddingBytes = (1024 * 1024) + 64;
        var ifdOffset = (uint)(8 + paddingBytes);
        var bpsOffset = ifdOffset + 2 + (4 * 12) + 4;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[8];
        header[0] = 0x49;
        header[1] = 0x49;
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], 42);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], ifdOffset);
        stream.Write(header);

        stream.Seek(ifdOffset, SeekOrigin.Begin);
        var ifd = new byte[2 + (4 * 12) + 4 + (spec.BitsPerSample.Length * 2)];
        BinaryPrimitives.WriteUInt16LittleEndian(ifd.AsSpan(0, 2), 4);
        WriteClassicIfdEntry(ifd.AsSpan(2, 12), new IfdEntrySpec { Tag = 256, Type = 4, Count = 1, ValueOrOffset = spec.Width });
        WriteClassicIfdEntry(ifd.AsSpan(14, 12), new IfdEntrySpec { Tag = 257, Type = 4, Count = 1, ValueOrOffset = spec.Height });
        WriteClassicIfdEntry(ifd.AsSpan(26, 12), new IfdEntrySpec { Tag = 258, Type = 3, Count = (uint)spec.BitsPerSample.Length, ValueOrOffset = bpsOffset });
        WriteClassicIfdEntry(ifd.AsSpan(38, 12), new IfdEntrySpec { Tag = 277, Type = 3, Count = 1, ValueOrOffset = (uint)spec.BitsPerSample.Length });
        var tailStart = 2 + (4 * 12) + 4;
        for (var i = 0; i < spec.BitsPerSample.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(ifd.AsSpan(tailStart + (i * 2), 2), spec.BitsPerSample[i]);
        }

        stream.Write(ifd);
    }

    private static void WriteClassicIfdEntry(Span<byte> entry, IfdEntrySpec spec)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry[..2], spec.Tag);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[2..4], spec.Type);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..8], spec.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..12], spec.ValueOrOffset);
    }

    private static StagedArtifactRasterSourceDescriptor MakeStagedDescriptor(
        string objectKey,
        byte[] bytes,
        RasterSourceDimensions dimensions)
    {
        var checksum = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new StagedArtifactRasterSourceDescriptor
        {
            ArtifactReference = "job-1:artifact:" + objectKey.Replace('/', '-'),
            Provider = CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = objectKey,
            Version = "sha256:" + checksum,
            Content = new RasterContentIdentity
            {
                SizeBytes = bytes.Length,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", checksum),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant:test",
                AuthorizationSnapshotReference = "workflow:test:submitter",
            },
            DeclaredDimensions = dimensions,
        };
    }

    private static ExecutionJobRecord BuildJobWithSources(
        string processId,
        params (string Name, StagedArtifactRasterSourceDescriptor Descriptor)[] sources)
    {
        var job = GdalJobFactory.Job(processId);
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal);
        foreach (var (name, descriptor) in sources)
        {
            parameters[GdalWorkerParameterKeys.StepRasterSourcePrefix + name] = RasterSourceJson.Serialize(descriptor);
        }

        return job with { Spec = job.Spec with { Parameters = parameters } };
    }

    private static void CleanupScratch(string scratch)
    {
        if (Directory.Exists(scratch))
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private sealed class CountingExecutor(string processId) : IProcessExecutor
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
}
