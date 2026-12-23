// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class GeoprocessingResultPackageFactoryOutputTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(ExecutionJobStatus.Failed, 1)]
    [InlineData(ExecutionJobStatus.Cancelled, 1)]
    [InlineData(ExecutionJobStatus.Failed, 2)]
    [InlineData(ExecutionJobStatus.Cancelled, 2)]
    public void Create_DuplicateLegacyReferences_ExposesOnlyCommittedOccurrences(
        ExecutionJobStatus status, int committedCount)
    {
        const string reference = "https://example.test/shared-output.geojson";
        var job = CreateSucceededJob(reference) with
        {
            Status = status,
            ArtifactReferences = [reference, reference, reference, "https://example.test/uncommitted.geojson"],
            CommittedEffectReferences = Enumerable.Repeat(reference, committedCount).ToArray()
        };

        var package = GeoprocessingResultPackageFactory.Create(job, Substitute.For<IProcessCatalog>());

        package.Artifacts.Should().HaveCount(committedCount);
        package.Artifacts.Should().OnlyContain(artifact => artifact.Uri == reference);
        package.Artifacts.Select(artifact => artifact.ArtifactId).Should().OnlyHaveUniqueItems();
    }

    [UnitTest]
    public void Create_UnsupportedDescriptorShapedReference_DoesNotLeakDescriptorJson()
    {
        var unsupported =
            "{\"outputType\":\"staged-object\",\"outputContractVersion\":999," +
            "\"jobId\":\"job-x\",\"attemptNumber\":1,\"outputName\":\"output1\"," +
            "\"content\":{\"sizeBytes\":10,\"mediaType\":\"image/tiff\"}," +
            "\"producingEngine\":\"gdal-worker\",\"provider\":\"Local\"," +
            "\"storeReference\":\"gp-outputs\",\"objectKey\":\"gp/outputs/job-x/a1/output1/secret.tif\"}";

        var package = GeoprocessingResultPackageFactory.Create(
            CreateSucceededJob(unsupported), Substitute.For<IProcessCatalog>());

        var artifact = package.Artifacts.Should().ContainSingle().Subject;
        artifact.Uri.Should().BeNull();
        artifact.ContentType.Should().BeNull();
        artifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.Unsupported)
            .WhoseValue.Should().Be("true");
        artifact.Metadata.Should().NotContainKey(RasterOutputArtifactMetadata.Staged);
    }

    [UnitTest]
    public void Create_BufferAggregateJobWithStepInputs_CopiesReportParametersToArtifactMetadata()
    {
        var job = CreateSucceededJob("https://example.test/buffer.geojson") with
        {
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "analytics.buffer-aggregate",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "analytics.buffer-aggregate",
                    [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.distance"] = "250",
                    [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.unit"] = "meters",
                    [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.dissolve"] = "true",
                }
            }
        };

        var package = GeoprocessingResultPackageFactory.Create(job, Substitute.For<IProcessCatalog>());

        var artifact = package.Artifacts.Should().ContainSingle().Subject;
        artifact.Metadata.Should().Contain("distance", "250");
        artifact.Metadata.Should().Contain("unit", "meters");
        artifact.Metadata.Should().Contain("dissolve", "true");
    }

    [UnitTest]
    public void Create_SupportedStagedDescriptor_UsesAuthenticatedContentRouteAsUri()
    {
        var descriptor = new StagedObjectRasterOutputDescriptor
        {
            JobId = "job-x",
            AttemptNumber = 1,
            OutputName = "output1",
            Content = new RasterContentIdentity
            {
                SizeBytes = 10,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", new string('a', 64)),
            },
            Grid = new RasterOutputGridSummary
            {
                Width = 32,
                Height = 16,
                BandCount = 1,
                BitsPerSample = 16,
                PixelScale = new RasterSourcePixelScale(2.5, 3.5),
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
            Provider = Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = "gp/outputs/job-x/a1/output1/result.tif",
        };

        var package = GeoprocessingResultPackageFactory.Create(
            CreateSucceededJob(RasterOutputJson.Serialize(descriptor)), Substitute.For<IProcessCatalog>());

        var artifact = package.Artifacts.Should().ContainSingle().Subject;
        artifact.Uri.Should().Be("/api/geoprocessing/jobs/job-x/artifacts/0/content");
        artifact.ContentType.Should().Be("image/tiff");
        artifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.Staged);
        artifact.Metadata[RasterOutputArtifactMetadata.ObjectKey].Should().Be(descriptor.ObjectKey);
        artifact.Metadata[RasterOutputArtifactMetadata.GridPixelScaleX].Should().Be("2.5");
        artifact.Metadata[RasterOutputArtifactMetadata.GridPixelScaleY].Should().Be("3.5");
        artifact.Metadata[RasterOutputArtifactMetadata.ContentRoute].Should().Be(
            "/api/geoprocessing/jobs/job-x/artifacts/0/content");
    }

    [UnitTest]
    public void ProjectStagedArtifactAvailability_MismatchedStore_RemovesCanonicalUri()
    {
        var package = CreateStagedPackage();
        var store = Substitute.For<IGeoprocessingOutputObjectStore>();
        store.Provider.Returns(Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.Local);
        store.StoreReference.Returns("different-store");

        var projected = GeoprocessingJobArtifactService.ProjectStagedArtifactAvailability(
            package, "job-x", store);

        var projectedArtifact = projected.Artifacts.Should().ContainSingle().Subject;
        projectedArtifact.Uri.Should().BeNull();
        projectedArtifact.Metadata.Should().NotContainKey(RasterOutputArtifactMetadata.ContentRoute);
        projectedArtifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.Staged);

        var durableArtifact = package.Artifacts.Should().ContainSingle().Subject;
        durableArtifact.Uri.Should().NotBeNull(
            "availability projection must not mutate the durable package");
        durableArtifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.ContentRoute);
    }

    [UnitTest]
    public void ProjectStagedArtifactAvailability_MatchingStore_UsesCanonicalUri()
    {
        var durablePackage = CreateStagedPackage();
        var package = durablePackage with
        {
            Artifacts = [durablePackage.Artifacts[0] with { Uri = null }]
        };
        var store = Substitute.For<IGeoprocessingOutputObjectStore>();
        store.Provider.Returns(Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.Local);
        store.StoreReference.Returns("gp-outputs");

        var projected = GeoprocessingJobArtifactService.ProjectStagedArtifactAvailability(
            package, "job-x", store);

        var artifact = projected.Artifacts.Should().ContainSingle().Subject;
        artifact.Uri.Should().Be("/api/geoprocessing/jobs/job-x/artifacts/0/content");
        artifact.Metadata[RasterOutputArtifactMetadata.ContentRoute].Should().Be(artifact.Uri);
    }

    [UnitTest]
    public void Create_StagedDescriptorWithoutChecksum_IsUnavailable()
    {
        var descriptor = new StagedObjectRasterOutputDescriptor
        {
            JobId = "job-x",
            AttemptNumber = 1,
            OutputName = "output1",
            Content = new RasterContentIdentity
            {
                SizeBytes = 10,
                MediaType = "image/tiff",
                Checksum = null,
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
            Provider = Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = "gp/outputs/job-x/a1/output1/result.tif",
        };

        var package = GeoprocessingResultPackageFactory.Create(
            CreateSucceededJob(RasterOutputJson.Serialize(descriptor)), Substitute.For<IProcessCatalog>());

        var artifact = package.Artifacts.Should().ContainSingle().Subject;
        artifact.Uri.Should().BeNull();
        artifact.ContentType.Should().BeNull();
        artifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.Unsupported);
        artifact.Metadata.Should().NotContainKey(RasterOutputArtifactMetadata.Staged);
        artifact.Metadata.Should().NotContainKey(RasterOutputArtifactMetadata.ContentRoute);
    }

    [UnitTest]
    public void Create_InlineDescriptorWithMismatchedChecksum_IsUnavailable()
    {
        var descriptor = new InlineRasterOutputDescriptor
        {
            JobId = "job-x",
            AttemptNumber = 1,
            OutputName = "output1",
            Payload = [1, 2, 3],
            Content = new RasterContentIdentity
            {
                SizeBytes = 3,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", new string('0', 64)),
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
        };

        var package = GeoprocessingResultPackageFactory.Create(
            CreateSucceededJob(RasterOutputJson.Serialize(descriptor)), Substitute.For<IProcessCatalog>());

        var artifact = package.Artifacts.Should().ContainSingle().Subject;
        artifact.Uri.Should().BeNull();
        artifact.ContentType.Should().BeNull();
        artifact.Metadata.Should().ContainKey(RasterOutputArtifactMetadata.Unsupported);
    }

    private static ExecutionJobRecord CreateSucceededJob(string reference)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = "job-x",
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = now.AddMinutes(-5),
            UpdatedAt = now,
            CompletedAt = now,
            AttemptCount = 1,
            ArtifactReferences = [reference],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "raster.resample"
            }
        };
    }

    private static AnalysisResultPackage CreateStagedPackage()
    {
        var descriptor = new StagedObjectRasterOutputDescriptor
        {
            JobId = "job-x",
            AttemptNumber = 1,
            OutputName = "output1",
            Content = new RasterContentIdentity
            {
                SizeBytes = 10,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", new string('a', 64)),
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
            Provider = Honua.Core.Features.Infrastructure.Domain.CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = "gp/outputs/job-x/a1/output1/result.tif",
        };

        return GeoprocessingResultPackageFactory.Create(
            CreateSucceededJob(RasterOutputJson.Serialize(descriptor)), Substitute.For<IProcessCatalog>());
    }
}
