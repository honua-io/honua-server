// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.Batch;
using Amazon.Batch.Model;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[SecurityTest]
[Protocol(TestProtocols.GPServer)]
[Operation(Operations.Security)]
public sealed class ManagedGpuPackTests
{
    private const string ValidDigest = "sha256:21432069250b9b3fc6312d429805be1b5a044b6d8a6427182d394b0030b8cc93";
    private const string ValidImage = "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string LahainaAoi = "[-156.70, 20.85, -156.65, 20.91]";

    [UnitTest]
    public void ReleaseLockV2_RoundTripsManagedPackMetadataAndCanonicalDigest()
    {
        var original = CreateValidV2Lock();
        var json = original.ToIndentedJson();
        var parsed = GpProcessReleaseLock.Parse(json);

        parsed.ManagedPack.Should().NotBeNull();
        parsed.ManagedPack!.ExecutionMode.Should().Be(GpReleaseManagedPack.BakedPackMode);
        parsed.ManagedPack.RuntimeProfile.Should().Be(RuntimeProfiles.GpuPack);
        parsed.ManagedPack.GpuResources.GpuCount.Should().Be(1);
        parsed.ManagedPack.GpuResources.MaxRetryAttempts.Should().Be(2);
        parsed.ManagedPack.AdmissionLimits.MaxAoiAreaKm2.Should().Be(500.0);
        parsed.ManagedPack.Weights!.Sha256.Should().Be(ValidDigest);
        parsed.Digest.Should().Be(original.Digest);
    }

    [UnitTest]
    public void PackAdmissionValidator_AcceptsBoundedLahainaInputsAndReturnsEstimate()
    {
        var pack = CreateValidV2Lock().ManagedPack!;
        var options = new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["earth-search.aws.element84.com"],
        };
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pre_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/pre",
            ["post_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/post",
            ["aoi_geojson"] = LahainaAoi,
        };

        var estimate = PackAdmissionValidator.ValidateAndEstimate(inputs, null, pack, options);

        estimate.AoiAreaKm2.Should().BeGreaterThan(20.0).And.BeLessThan(60.0);
        estimate.EstimatedTiles.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(256);
        estimate.EstimatedGpuMinutes.Should().BeGreaterThan(0);
    }

    [UnitTheory]
    [InlineData("gp.resource.gpu_count", "8")]
    [InlineData("gp.resource.timeout_seconds", "86400")]
    [InlineData("batch.vcpus", "64")]
    [InlineData("resourceHints", "{\"gpu\":4}")]
    public void PackAdmissionValidator_RejectsCallerResourceOverrides(string key, string value)
    {
        var pack = CreateValidV2Lock().ManagedPack!;
        var options = new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["earth-search.aws.element84.com"],
        };
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pre_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/pre",
            ["post_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/post",
            ["aoi_geojson"] = LahainaAoi,
            [key] = value,
        };

        Action act = () => PackAdmissionValidator.ValidateAndEstimate(inputs, null, pack, options);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*release lock*");
    }

    [UnitTheory]
    [InlineData("http://earth-search.aws.element84.com/v1/items/1")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://127.0.0.1/internal")]
    [InlineData("https://evil.example.com/stac/item.json")]
    public void PackAdmissionValidator_RejectsDisallowedOrSsrfStacUrls(string badUrl)
    {
        var pack = CreateValidV2Lock().ManagedPack!;
        var options = new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["earth-search.aws.element84.com"],
        };
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pre_stac_item_url"] = badUrl,
            ["post_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/post",
            ["aoi_geojson"] = LahainaAoi,
        };

        Action act = () => PackAdmissionValidator.ValidateAndEstimate(inputs, null, pack, options);
        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    public void PackAdmissionValidator_RejectsOversizedAoi()
    {
        var pack = CreateValidV2Lock().ManagedPack!;
        var options = new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["earth-search.aws.element84.com"],
        };
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pre_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/pre",
            ["post_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/post",
            ["aoi_geojson"] = "[-157.0, 20.0, -156.0, 21.0]", // ~11,500 km² >> 500 km²
        };

        Action act = () => PackAdmissionValidator.ValidateAndEstimate(inputs, null, pack, options);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*ceiling*");
    }

    [UnitTheory]
    [InlineData("[\"bad\", 20.0, -156.0, 21.0]")]
    [InlineData("[null, 20.0, -156.0, 21.0]")]
    [InlineData("[true, 20.0, -156.0, 21.0]")]
    [InlineData("[1e999, 20.0, -156.0, 21.0]")]
    [InlineData("{\"type\":\"Point\",\"coordinates\":[1e999,20.0]}")]
    public void PackAdmissionValidator_RejectsNonNumericOrOverflowingAoiCoordinates(string badAoi)
    {
        var pack = CreateValidV2Lock().ManagedPack!;
        var options = new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["earth-search.aws.element84.com"],
        };
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pre_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/pre",
            ["post_stac_item_url"] = "https://earth-search.aws.element84.com/v1/collections/sentinel-2-l2a/items/post",
            ["aoi_geojson"] = badAoi,
        };

        Action act = () => PackAdmissionValidator.ValidateAndEstimate(inputs, null, pack, options);
        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ExecutionAdmissionEvaluator_EnforcesPerPartitionGpuConcurrencyLimit()
    {
        var activeGpuJob = new ExecutionJobRecord
        {
            OperationId = "gpu-active-1",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "nvidia.geonemo.wildfire_burn_impact",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionAdmissionEvaluator.PartitionKeyParameterKey] = "tenant-a",
                    ["batch.gpu_count"] = "1",
                },
            },
        };

        var store = Substitute.For<IExecutionJobStore>();
        store.ListActiveAsync(null, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ExecutionJobRecord>>([activeGpuJob]));

        var opts = Substitute.For<IOptionsMonitor<ExecutionAdmissionOptions>>();
        opts.CurrentValue.Returns(new ExecutionAdmissionOptions
        {
            Enabled = true,
            MaxConcurrentJobsPerPartition = 10,
            MaxConcurrentJobsGlobal = 50,
            MaxConcurrentGpuJobsPerPartition = 1,
            MaxConcurrentGpuJobsGlobal = 4,
            MaxCostWeightPerPartition = 1000,
        });

        var evaluator = new ExecutionAdmissionEvaluator(
            opts,
            TimeProvider.System,
            NullLogger<ExecutionAdmissionEvaluator>.Instance,
            store);

        var decision = await evaluator.EvaluateAsync(new ExecutionAdmissionRequest
        {
            JobKind = ExecutionJobKind.Geoprocessing,
            PartitionKey = "tenant-a",
            PrincipalId = "user-1",
            EstimatedCostWeight = 20,
            IsGpuJob = true,
        });

        decision.Outcome.Should().Be(ExecutionAdmissionOutcome.Denied);
        decision.PolicyRef.Should().Be("concurrency:gpu:per-partition");
    }

    [UnitTest]
    public void ValidateCredentialFreeGpuDefinition_AcceptsHardenedEc2Definition()
    {
        var def = CreateHardenedGpuJobDefinition();
        Action act = () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
            def,
            [new AwsBatchEnvironmentOverride("HONUA_JOB_REDEMPTION_CODE", new string('a', 64))],
            expectedGpuCount: 1);

        act.Should().NotThrow();
    }

    [UnitTest]
    public void ValidateCredentialFreeGpuDefinition_RejectsEscapeRoutesAndSecretOverrides()
    {
        var withJobRole = CreateHardenedGpuJobDefinition();
        withJobRole.ContainerProperties.JobRoleArn = "arn:aws:iam::123456789012:role/bad";
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(withJobRole, [], 1));

        var withDevices = CreateHardenedGpuJobDefinition();
        withDevices.ContainerProperties.LinuxParameters.Devices = [new Device { HostPath = "/dev/sda" }];
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(withDevices, [], 1));

        var withMounts = CreateHardenedGpuJobDefinition();
        withMounts.ContainerProperties.MountPoints = [new MountPoint { ContainerPath = "/host", SourceVolume = "v" }];
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(withMounts, [], 1));

        var withEcsProps = CreateHardenedGpuJobDefinition();
        withEcsProps.EcsProperties = new EcsProperties();
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(withEcsProps, [], 1));

        var validDef = CreateHardenedGpuJobDefinition();
        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
                validDef,
                [new AwsBatchEnvironmentOverride("HONUA_MODEL_WEIGHTS_URL", "https://s3.example/presigned")],
                1));

        Assert.Throws<InvalidOperationException>(() =>
            AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
                validDef,
                [new AwsBatchEnvironmentOverride("HONUA_JOB_TOKEN", "leaked")],
                1));
    }

    [UnitTest]
    public void ResultPackageFactory_ProjectsCustomArtifactsAndStampsServerProvenance()
    {
        var scarArtifact = new CustomCodeArtifactDescriptor
        {
            JobId = "gpu-job-1",
            Attempt = 1,
            Name = "burn_scars.parquet",
            ObjectKey = "gp/custom-artifacts/gpu-job-1/a1/burn_scars.parquet",
            Provider = CloudStorageProvider.AwsS3,
            ContentType = "application/octet-stream",
            SizeBytes = 12345,
            Sha256 = "abcd1234",
            State = "available",
        };
        var previewArtifact = scarArtifact with
        {
            Name = "burn_severity_preview.tif",
            ObjectKey = "gp/custom-artifacts/gpu-job-1/a1/burn_severity_preview.tif",
        };
        var internalJournal = scarArtifact with
        {
            Name = HarnessEvents.FileName,
            ObjectKey = "gp/custom-artifacts/gpu-job-1/a1/" + HarnessEvents.FileName,
        };

        var job = new ExecutionJobRecord
        {
            OperationId = "gpu-job-1",
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences =
            [
                scarArtifact.Serialize(),
                previewArtifact.Serialize(),
                internalJournal.Serialize(),
            ],
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "nvidia.geonemo.wildfire_burn_impact",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [GpProcessReleaseAdmission.ReleaseProcessParam] = "nvidia.geonemo.wildfire_burn_impact",
                    [GpProcessReleaseAdmission.ReleaseLockDigestParam] = ValidDigest,
                    [GpProcessReleaseAdmission.WorkerImageParam] = ValidImage,
                    [CustomCodeJobContract.WeightsSha256Param] = ValidDigest,
                },
            },
        };

        var pkg = GeoprocessingResultPackageFactory.Create(job, new BuiltInProcessCatalog());

        pkg.Artifacts.Should().HaveCount(2); // Internal honua-events.v1.jsonl excluded
        pkg.Artifacts[0].Kind.Should().Be(ArtifactKind.FeatureLayer);
        pkg.Artifacts[0].Uri.Should().Contain("/api/geoprocessing/jobs/gpu-job-1/custom-artifacts/burn_scars.parquet?attempt=1");
        pkg.Artifacts[1].Kind.Should().Be(ArtifactKind.Raster);
        pkg.Provenance.ReleaseLockDigest.Should().Be(ValidDigest);
        pkg.Provenance.RuntimeImageDigest.Should().Be("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        pkg.Provenance.WeightsSha256.Should().Be(ValidDigest);
    }

    [UnitTest]
    public void OperatingSkillsResource_EmbedsWildfireBurnImpactSkill()
    {
        const string expectedUri = "skill://honua-wildfire-burn-impact/SKILL.md";
        OperatingSkillsResource.Instance.CanHandle(expectedUri).Should().BeTrue();
        OperatingSkillsResource.Instance.Skills.Should().Contain(s => s.Uri == expectedUri);
    }

    private static JobDefinition CreateHardenedGpuJobDefinition() => new()
    {
        JobDefinitionArn = "arn:aws:batch:us-west-2:123456789012:job-definition/honua-gpu:1",
        PlatformCapabilities = ["EC2"],
        ContainerProperties = new ContainerProperties
        {
            Image = ValidImage,
            User = "1001:1001",
            Privileged = false,
            ReadonlyRootFilesystem = true,
            ExecutionRoleArn = "arn:aws:iam::123456789012:role/honua-gpu-batch-exec",
            ResourceRequirements =
            [
                new ResourceRequirement { Type = ResourceType.GPU, Value = "1" },
                new ResourceRequirement { Type = ResourceType.VCPU, Value = "4" },
                new ResourceRequirement { Type = ResourceType.MEMORY, Value = "14336" },
            ],
            LinuxParameters = new LinuxParameters
            {
                SharedMemorySize = 8192,
                Tmpfs = [new Tmpfs { ContainerPath = "/work", Size = 2048, MountOptions = ["noexec", "nosuid", "nodev"] }],
            },
            Environment = [new Amazon.Batch.Model.KeyValuePair { Name = "AWS_EC2_METADATA_DISABLED", Value = "true" }],
        },
    };

    private static GpProcessReleaseLock CreateValidV2Lock() => new()
    {
        Process = new GpReleaseProcess
        {
            Name = "wildfire-burn-impact",
            Version = "0.1.0",
            Runtime = "python",
            Entrypoint = "packs.wildfire_burn_impact.tool:execute",
            Contract = new GpReleaseContract
            {
                InputSchemaSha256 = ValidDigest,
                OutputSchemaSha256 = ValidDigest,
            },
        },
        Source = new GpReleaseSource
        {
            Repository = "honua-io/honua-nvidia-packs",
            Sha = "e2f4fc575711fd6ed2c84bc2ab7e2926d6395286",
            DescriptorPath = "packs/wildfire_burn_impact/pack.yaml",
        },
        DependencyLock = new GpReleaseFileDigest
        {
            Path = "requirements.lock",
            Sha256 = ValidDigest,
        },
        RuntimeImage = new GpReleaseRuntimeImage
        {
            Reference = ValidImage,
            Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        },
        WorkflowVersion = "1.0.0",
        ConfigurationReferences = [],
        Targets =
        [
            new GpReleaseTarget
            {
                Kind = "aws-batch",
                WorkerImageDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                JobDefinitionName = "honua-gpu-nvidia-geoai",
            }
        ],
        Compatibility = new GpReleaseCompatibility
        {
            ServerContractVersion = new GpReleaseContractWindow { Minimum = 1, Maximum = 1 },
        },
        Artifacts =
        [
            new GpReleaseArtifact { Name = "burn_scars.parquet", Sha256 = ValidDigest, SizeBytes = 1024 }
        ],
        ValidationReceipts =
        [
            new GpReleaseValidationReceipt { Name = "gpu-smoke", Sha256 = ValidDigest, Status = "pass" }
        ],
        GeneratedAt = "2026-12-10T19:00:00Z",
        ManagedPack = new GpReleaseManagedPack
        {
            ExecutionMode = GpReleaseManagedPack.BakedPackMode,
            RuntimeProfile = RuntimeProfiles.GpuPack,
            GpuResources = new GpReleaseGpuResources(),
            AdmissionLimits = new GpReleaseAdmissionLimits(),
            Weights = new GpReleaseWeights
            {
                Strategy = "broker-fetch",
                ModelId = "clay-v1.5-sentinel2",
                ArtifactId = "clay-v1.5.ckpt",
                Sha256 = ValidDigest,
                ObjectKey = "models/clay/clay-v1.5.ckpt",
            },
            ProtocolMetadata = new GpReleaseProtocolMetadata
            {
                OgcProcessId = "nvidia.geonemo.wildfire_burn_impact",
                GpServerTaskName = "WildfireBurnImpact",
                SkillName = "honua-wildfire-burn-impact",
                Title = "Wildfire Burn Impact (NVIDIA GeoNeMo)",
            },
        },
    };
}
