// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterIngestJobExecutorTests
{
    private const string ScratchSuite = "honua-gdal-ingest-test";

    private const string ValidProbeJson = """
        {
          "driverShortName": "GTiff",
          "size": [512, 512],
          "geoTransform": [-122.5, 0.001, 0.0, 38.0, 0.0, -0.001],
          "coordinateSystem": { "wkt": "GEOGCRS[\"WGS 84\",DATUM[\"WGS84\"]]" },
          "bands": [{ "band": 1, "type": "Byte", "block": [256, 256] }]
        }
        """;

    [UnitTest]
    [Trait("Tier", "Fast")]
    public async Task ExecuteAsync_ValidStagedInput_NormalizesToCogWithOverviewsAndPublishesStagedDescriptor()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var inputBytes = TiffHeaderBuilder.Classic(width: 512, height: 512, bands: 1, bits: 8, littleEndian: true);
        var outputBytes = TiffHeaderBuilder.Classic(width: 512, height: 512, bands: 1, bits: 8, littleEndian: true);
        const string inputKey = "gp/outputs/ingest-1/a1/input/source.tif";
        store.Objects[inputKey] = inputBytes;

        var (runner, translateArgs) = CreateIngestRunner(ValidProbeJson, outputBytes);
        var dispatcher = CreateDispatcher(scratch, store, runner);
        var job = BuildStagedIngestJob(new StagedJobSeed("ingest-1", inputKey, inputBytes) { Srid = 4326, NoData = -9999d });
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await dispatcher.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        translateArgs.Should().ContainInOrder("-of", "COG", "-co", "BLOCKSIZE=256", "-co", "COMPRESS=DEFLATE", "-co", "OVERVIEWS=AUTO", "-co", "RESAMPLING=NEAREST");
        translateArgs.Should().ContainInOrder("-a_srs", "EPSG:4326");
        translateArgs.Should().ContainInOrder("-a_nodata", "-9999");
        context.Artifacts.Should().ContainSingle();
        var descriptor = RasterOutputJson.Deserialize(context.Artifacts[0]).Should().BeOfType<StagedObjectRasterOutputDescriptor>().Subject;
        descriptor.OutputName.Should().Be(StagedRasterImportConstants.OutputName);
        descriptor.Content.SizeBytes.Should().Be(outputBytes.Length);
        store.Objects.Should().ContainKey(descriptor.ObjectKey);
    }

    [UnitTest]
    [Trait("Tier", "Fast")]
    public async Task ExecuteAsync_MissingGeoTransformOrCrs_FailsClosedAsNonRetryableInvalidInput()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var inputBytes = TiffHeaderBuilder.Classic(width: 512, height: 512, bands: 1, bits: 8, littleEndian: true);
        const string inputKey = "gp/outputs/ingest-nocrs/a1/input/source.tif";
        store.Objects[inputKey] = inputBytes;

        const string probeWithoutCrs = """
            {
              "driverShortName": "GTiff",
              "size": [512, 512],
              "geoTransform": [-122.5, 0.001, 0.0, 38.0, 0.0, -0.001],
              "bands": [{ "band": 1, "type": "Byte", "block": [256, 256] }]
            }
            """;
        var (runner, translateArgs) = CreateIngestRunner(probeWithoutCrs, inputBytes);
        var dispatcher = CreateDispatcher(scratch, store, runner);
        var job = BuildStagedIngestJob(new StagedJobSeed("ingest-nocrs", inputKey, inputBytes));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await dispatcher.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse(result.ErrorMessage);
        result.ErrorMessage.Should().Contain("CRS");
        translateArgs.Should().BeEmpty();
        context.Artifacts.Should().BeEmpty();
    }

    [UnitTest]
    [Trait("Tier", "Fast")]
    public async Task ExecuteAsync_GdalTranslateFailure_CleansScratchWorkspaceAndPublishesNoArtifact()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var inputBytes = TiffHeaderBuilder.Classic(width: 512, height: 512, bands: 1, bits: 8, littleEndian: true);
        const string inputKey = "gp/outputs/ingest-fail/a1/input/source.tif";
        store.Objects[inputKey] = inputBytes;

        var (runner, _) = CreateIngestRunner(ValidProbeJson, outputBytes: null);
        var dispatcher = CreateDispatcher(scratch, store, runner);
        var job = BuildStagedIngestJob(new StagedJobSeed("ingest-fail", inputKey, inputBytes) { Srid = 4326 });
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await dispatcher.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        context.Artifacts.Should().BeEmpty();
        Directory.GetDirectories(scratch).Should().BeEmpty("scratch attempt directories must be cleaned up on failure");
    }

    [UnitTest]
    [Trait("Tier", "Fast")]
    public async Task ExecuteAsync_RemoteVsiCogSourceWithSidecars_FailsClosedAsNonRetryableInvalidInput()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        var (runner, _) = CreateIngestRunner(ValidProbeJson, outputBytes: null);
        var dispatcher = CreateDispatcher(scratch, store, runner);
        var job = BuildRemoteCogIngestJobWithSidecar("ingest-vsi-sidecar");
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await dispatcher.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse(result.ErrorMessage);
        result.ErrorMessage.Should().Contain("sidecar");
        runner.Invocations.Should().BeEmpty();
        context.Artifacts.Should().BeEmpty();
    }

    private static ExecutionJobRecord BuildRemoteCogIngestJobWithSidecar(string operationId) => new()
    {
        OperationId = operationId,
        Status = ExecutionJobStatus.Running,
        AttemptCount = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.AwsBatch,
            Backend = "local",
            Kind = ExecutionJobKind.Geoprocessing,
            RuntimeProfile = RuntimeProfiles.Native,
            WorkloadName = StagedRasterImportConstants.ProcessId,
            ContractVersion = RasterSourceContract.JobContractVersion,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GdalWorkerParameterKeys.ProcessDefinitions] = StagedRasterImportConstants.ProcessId,
                [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(BuildRemoteCogDescriptor()),
                [GdalWorkerParameterKeys.OutputNamePrefix + "0"] = StagedRasterImportConstants.OutputName,
                [StagedRasterImportConstants.ParamWorldFileContent] = "0.001\n0\n0\n-0.001\n-122.5\n38.0\n",
            },
        },
    };

    private static ObjectStoreCogRasterSourceDescriptor BuildRemoteCogDescriptor() => new()
    {
        Version = "v1",
        Provider = CloudStorageProvider.AwsS3,
        StoreReference = "imagery-bucket",
        ObjectKey = "ortho/sample.tif",
        Content = new RasterContentIdentity
        {
            SizeBytes = 65_536,
            MediaType = "image/tiff",
            ETag = "\"etag-v1\"",
        },
        DeclaredDimensions = new RasterSourceDimensions(512, 512, 1, 8),
        SecurityContext = new RasterSecurityContextReference
        {
            TenantId = "default",
            AuthorizationSnapshotReference = "test",
        },
    };

    private static GdalDispatchJobExecutor CreateDispatcher(
        string scratch,
        GdalArtifactPublisherTests.InMemoryOutputObjectStore store,
        IGdalCommandRunner runner)
    {
        var opts = GdalJobFactory.Options(scratch);
        var executor = new GdalRasterIngestJobExecutor(runner, opts, NullLogger<GdalRasterIngestJobExecutor>.Instance);
        return new GdalDispatchJobExecutor(
            [executor],
            NullLogger<GdalDispatchJobExecutor>.Instance,
            store,
            GdalJobFactory.StagingOptions(),
            opts);
    }

    private sealed record StagedJobSeed(string OperationId, string ObjectKey, byte[] Bytes)
    {
        public int? Srid { get; init; }
        public double? NoData { get; init; }
    }

    private static ExecutionJobRecord BuildStagedIngestJob(StagedJobSeed seed)
    {
        var descriptor = BuildStagedSourceDescriptor(seed);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GdalWorkerParameterKeys.ProcessDefinitions] = StagedRasterImportConstants.ProcessId,
            [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(descriptor),
            [GdalWorkerParameterKeys.OutputNamePrefix + "0"] = StagedRasterImportConstants.OutputName,
            [GdalWorkerParameterKeys.OutputRegistrationPrefix + StagedRasterImportConstants.OutputName] = "postgis:7",
        };
        if (seed.Srid.HasValue) parameters[StagedRasterImportConstants.ParamStepSrid] = seed.Srid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (seed.NoData.HasValue) parameters[StagedRasterImportConstants.ParamStepNoData] = seed.NoData.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        return new ExecutionJobRecord
        {
            OperationId = seed.OperationId,
            Status = ExecutionJobStatus.Running,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "local",
                Kind = ExecutionJobKind.Geoprocessing,
                RuntimeProfile = RuntimeProfiles.Native,
                WorkloadName = StagedRasterImportConstants.ProcessId,
                ContractVersion = RasterSourceContract.JobContractVersion,
                Parameters = parameters,
            },
        };
    }

    private static StagedArtifactRasterSourceDescriptor BuildStagedSourceDescriptor(StagedJobSeed seed) => new()
    {
        Version = "v1",
        ArtifactReference = $"honua-staged:v1:{seed.OperationId}",
        Provider = CloudStorageProvider.Local,
        StoreReference = "gp-outputs",
        ObjectKey = seed.ObjectKey,
        Content = new RasterContentIdentity
        {
            SizeBytes = seed.Bytes.Length,
            MediaType = "image/tiff",
            Checksum = new RasterChecksum("sha256", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(seed.Bytes)).ToLowerInvariant()),
        },
        DeclaredDimensions = new RasterSourceDimensions(512, 512, 1, 8),
        SecurityContext = new RasterSecurityContextReference
        {
            TenantId = "default",
            AuthorizationSnapshotReference = "test",
        },
    };

    private static (FakeGdalCommandRunner Runner, List<string> TranslateArgs) CreateIngestRunner(
        string probeJson,
        byte[]? outputBytes)
    {
        var translateArgs = new List<string>();
        var runner = new FakeGdalCommandRunner((executable, arguments, _) =>
        {
            if (string.Equals(executable, "gdalinfo", StringComparison.OrdinalIgnoreCase))
            {
                return new GdalCommandResult { ExitCode = 0, StandardOutput = probeJson };
            }

            translateArgs.AddRange(arguments);
            if (outputBytes is null)
            {
                return new GdalCommandResult { ExitCode = 1, StandardError = "ERROR 1: simulated worker failure" };
            }

            File.WriteAllBytes(arguments[^1], outputBytes);
            return new GdalCommandResult { ExitCode = 0 };
        });
        return (runner, translateArgs);
    }
}
