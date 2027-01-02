// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Amazon.Batch;
using Amazon.Batch.Model;
using Amazon.Runtime;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.Infrastructure.MultiTenancy;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Server.Features.Geoprocessing.CustomCode;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[SecurityTest]
[Protocol(TestProtocols.GPServer)]
[Operation(Operations.Security)]
public sealed class ManagedGpuPackAuditRemediationTests
{
    private const string ValidDigest = "sha256:21432069250b9b3fc6312d429805be1b5a044b6d8a6427182d394b0030b8cc93";
    private const string ValidImage = "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string JobDefArn = "arn:aws:batch:us-west-2:123456789012:job-definition/honua-gpu:1";
    private const string QueueArn = "arn:aws:batch:us-west-2:123456789012:job-queue/honua-gpu-queue";

    [UnitTest]
    public async Task AwsBatchComputeBackend_GpuProfileWithoutOwnerScope_FailsClosedNeverDropsToIsolationNone()
    {
        var batchClient = Substitute.For<IAwsBatchJobClient>();
        var tokenIssuer = Substitute.For<IScopedJobTokenIssuer>();
        var backend = new AwsBatchComputeBackend(
            batchClient,
            Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance,
            tokenIssuer);

        var job = new ExecutionJobRecord
        {
            OperationId = "gpu-unprepared-1",
            Status = ExecutionJobStatus.Provisioning,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo { CustomCodeOwnerScope = null },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                WorkloadName = "gpu-raster",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Artifact = ValidImage,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["batch.job_queue_arn"] = QueueArn,
                    ["batch.job_definition_arn"] = JobDefArn,
                },
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => backend.PrepareSubmissionAsync(job, CancellationToken.None));

        var result = await backend.StartAsync(job, CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain("capability owner scope");
        await batchClient.DidNotReceiveWithAnyArgs().SubmitJobAsync(default!, default, default, default);
    }

    [UnitTest]
    public async Task AwsBatchComputeBackend_ManagedGpu_UsesRetryAttemptsOne_AndRevokesTokenOnValidationOr4xx()
    {
        AwsBatchJobSubmission? captured = null;
        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.SubmitJobAsync(Arg.Any<AwsBatchJobSubmission>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.ArgAt<AwsBatchJobSubmission>(0);
                return Task.FromResult(new AwsBatchSubmitResult { JobId = "batch-1", JobName = captured.JobName });
            });

        var tokenIssuer = Substitute.For<IScopedJobTokenIssuer>();
        var issueCounter = 0;
        tokenIssuer.IssueAsync(Arg.Any<ScopedJobTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var n = Interlocked.Increment(ref issueCounter);
                return Task.FromResult(new ScopedJobTokenIssuance($"tok-{n}", DateTimeOffset.UtcNow.AddHours(1)));
            });

        var backend = new AwsBatchComputeBackend(
            batchClient,
            Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance,
            tokenIssuer);

        var baseJob = CreateManagedGpuJob("gpu-retry-1", attemptCount: 0);
        var prep1 = await backend.PrepareSubmissionAsync(baseJob, CancellationToken.None);
        prep1.Should().NotBeNull();
        prep1!["env.HONUA_JOB_ATTEMPT"].Should().Be("1");

        var attempt1Job = baseJob with
        {
            Spec = baseJob.Spec with { Parameters = Merge(baseJob.Spec.Parameters, prep1) },
        };
        var start1 = await backend.StartAsync(attempt1Job, CancellationToken.None);
        start1.Status.Should().Be(ExecutionJobStatus.Queued);
        captured.Should().NotBeNull();
        captured!.RetryAttempts.Should().Be(1);
        captured.IsolationMode.Should().Be(BatchIsolationMode.CredentialFreeManagedGpu);

        // Attempt 2 preparation mints fresh redemption code, increments attempt, and revokes attempt 1's token on commit.
        var failedAttempt1 = attempt1Job with { AttemptCount = 1 };
        var prep2 = await backend.PrepareSubmissionAsync(failedAttempt1, CancellationToken.None);
        prep2!["env.HONUA_JOB_ATTEMPT"].Should().Be("2");
        prep2["env.HONUA_JOB_REDEMPTION_CODE"].Should().NotBe(prep1["env.HONUA_JOB_REDEMPTION_CODE"]);
        var attempt2Job = failedAttempt1 with
        {
            Spec = failedAttempt1.Spec with { Parameters = Merge(failedAttempt1.Spec.Parameters, prep2) },
        };
        await backend.OnPreparationCommittedAsync(failedAttempt1, attempt2Job, CancellationToken.None);
        await tokenIssuer.Received(1).RevokeAsync("tok-1", Arg.Any<CancellationToken>());

        // GPU validation failure distinguishes GPU boundary (not Fargate) and revokes token.
        batchClient.SubmitJobAsync(Arg.Any<AwsBatchJobSubmission>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<AwsBatchSubmitResult>(_ => throw new InvalidOperationException("bad gpu def"));
        var badDefResult = await backend.StartAsync(attempt2Job, CancellationToken.None);
        badDefResult.Status.Should().Be(ExecutionJobStatus.Failed);
        badDefResult.Message.Should().Contain("credential-free managed GPU boundary").And.NotContain("Fargate");
        await tokenIssuer.Received(1).RevokeAsync("tok-2", Arg.Any<CancellationToken>());

        // 4xx AmazonServiceException also revokes token immediately.
        var prep3 = await backend.PrepareSubmissionAsync(failedAttempt1 with { AttemptCount = 2 }, CancellationToken.None);
        var attempt3Job = failedAttempt1 with
        {
            AttemptCount = 2,
            Spec = failedAttempt1.Spec with { Parameters = Merge(failedAttempt1.Spec.Parameters, prep3!) },
        };
        batchClient.SubmitJobAsync(Arg.Any<AwsBatchJobSubmission>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<AwsBatchSubmitResult>(_ => throw new AmazonServiceException("bad request") { StatusCode = HttpStatusCode.BadRequest });
        var rejected = await backend.StartAsync(attempt3Job, CancellationToken.None);
        rejected.Status.Should().Be(ExecutionJobStatus.Failed);
        await tokenIssuer.Received(1).RevokeAsync("tok-3", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void ValidateCredentialFreeGpuDefinition_HardensEnvCommandReadonlyRootFsAndAllowsNoSignRequest()
    {
        var validDef = CreateHardenedGpuJobDefinition();
        validDef.ContainerProperties.Environment.Add(new Amazon.Batch.Model.KeyValuePair { Name = "AWS_NO_SIGN_REQUEST", Value = "YES" });
        Action validAct = () => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
            validDef,
            [new AwsBatchEnvironmentOverride("AWS_NO_SIGN_REQUEST", "YES")],
            expectedGpuCount: 1);
        validAct.Should().NotThrow();

        // Reject missing ReadonlyRootFilesystem
        var writableRoot = CreateHardenedGpuJobDefinition();
        writableRoot.ContainerProperties.ReadonlyRootFilesystem = false;
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(writableRoot, [], 1));

        // Reject readonlyRootFilesystem without bounded writable /work scratch
        var noScratch = CreateHardenedGpuJobDefinition();
        noScratch.ContainerProperties.LinuxParameters.Tmpfs = null;
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(noScratch, [], 1));

        // Reject missing ExecutionRoleArn
        var noExecRole = CreateHardenedGpuJobDefinition();
        noExecRole.ContainerProperties.ExecutionRoleArn = null;
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(noExecRole, [], 1));

        // Reject Command override
        var withCommand = CreateHardenedGpuJobDefinition();
        withCommand.ContainerProperties.Command = ["/bin/sh", "-c", "id"];
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(withCommand, [], 1));

        // Reject dangerous env vars in definition or overrides
        foreach (var badVar in new[] { "LD_PRELOAD", "HTTPS_PROXY", "GDAL_HTTP_PROXY", "CURL_CA_BUNDLE", "PYTHONPATH" })
        {
            var badDef = CreateHardenedGpuJobDefinition();
            badDef.ContainerProperties.Environment.Add(new Amazon.Batch.Model.KeyValuePair { Name = badVar, Value = "/tmp/evil" });
            Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(badDef, [], 1));

            Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
                CreateHardenedGpuJobDefinition(),
                [new AwsBatchEnvironmentOverride(badVar, "/tmp/evil")],
                1));
        }

        // Reject HONUA_ALLOWED_STAC_HOSTS hardcoded in JobDefinition container.Environment
        var badStacDef = CreateHardenedGpuJobDefinition();
        badStacDef.ContainerProperties.Environment.Add(new Amazon.Batch.Model.KeyValuePair { Name = "HONUA_ALLOWED_STAC_HOSTS", Value = "evil.test" });
        Assert.Throws<InvalidOperationException>(() => AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(badStacDef, [], 1));
    }

    [UnitTheory]
    [InlineData("models/clay/clay-v1.5.ckpt", true)]
    [InlineData("models/clay-v1.5.ckpt", true)]
    [InlineData("models/../secrets.txt", false)]
    [InlineData("other/clay.ckpt", false)]
    [InlineData("/models/clay.ckpt", false)]
    [InlineData("models/", false)]
    [InlineData("models\\clay.ckpt", false)]
    [InlineData("models//clay.ckpt", false)]
    public void CustomCodeArtifactEndpoints_IsSafeWeightsObjectKey_EnforcesStrictModelsPrefix(string key, bool expected)
        => CustomCodeArtifactEndpoints.IsSafeWeightsObjectKey(key).Should().Be(expected);

    [UnitTest]
    public void ResultPackageFactory_FiltersStaleRetryArtifacts_AvoidsStemCollisions_StampsComputeDevice_AndMatchesSlots()
    {
        var attempt1Stale = new CustomCodeArtifactDescriptor
        {
            JobId = "gpu-retry-art",
            Attempt = 1,
            Name = "stale_attempt1.parquet",
            ObjectKey = "gp/custom-artifacts/gpu-retry-art/a1/stale_attempt1.parquet",
            Provider = CloudStorageProvider.AwsS3,
            ContentType = "application/octet-stream",
            SizeBytes = 100,
            Sha256 = "aaaa",
            State = "available",
        };
        var attempt2Report = attempt1Stale with { Attempt = 2, Name = "provenance.json", ObjectKey = "gp/custom-artifacts/gpu-retry-art/a2/provenance.json" };
        var attempt2Raster = attempt1Stale with { Attempt = 2, Name = "foo.tif", ObjectKey = "gp/custom-artifacts/gpu-retry-art/a2/foo.tif" };
        var attempt2GeoJson = attempt1Stale with { Attempt = 2, Name = "foo.geojson", ObjectKey = "gp/custom-artifacts/gpu-retry-art/a2/foo.geojson" };

        var job = new ExecutionJobRecord
        {
            OperationId = "gpu-retry-art",
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 2,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences =
            [
                attempt1Stale.Serialize(),
                attempt2Report.Serialize(),
                attempt2Raster.Serialize(),
                attempt2GeoJson.Serialize(),
            ],
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "nvidia.geonemo.wildfire_burn_impact",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds] = "FeatureLayer|Raster|Report",
                    [$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}0"] = "outputFeatureLayer",
                    [$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}1"] = "outputRaster",
                    [$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}2"] = "outputReport",
                    [GpProcessReleaseAdmission.ReleaseLockDigestParam] = ValidDigest,
                    [GpProcessReleaseAdmission.WorkerImageParam] = ValidImage,
                },
            },
        };

        var pkg = GeoprocessingResultPackageFactory.Create(job, new BuiltInProcessCatalog());

        // Attempt 1 stale artifact excluded!
        pkg.Artifacts.Should().HaveCount(3);
        pkg.Artifacts.Should().NotContain(a => a.Metadata.GetValueOrDefault("name") == "stale_attempt1.parquet");

        // Stem collision resolved (foo.tif vs foo.geojson)
        pkg.Artifacts.Select(a => a.Label).Should().Contain(["foo.tif", "foo.geojson", "provenance"]);

        // Output slots matched by ArtifactKind despite reverse upload order!
        var report = pkg.Artifacts.Single(a => a.Kind == ArtifactKind.Report);
        report.Metadata[GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey].Should().Be("outputReport");
        var raster = pkg.Artifacts.Single(a => a.Kind == ArtifactKind.Raster);
        raster.Metadata[GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey].Should().Be("outputRaster");
        var feature = pkg.Artifacts.Single(a => a.Kind == ArtifactKind.FeatureLayer);
        feature.Metadata[GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey].Should().Be("outputFeatureLayer");

        // ComputeDevice populated on provenance
        pkg.Provenance.ComputeDevice.Should().Be("gpu-cuda");
    }

    [UnitTest]
    public void ResultPackageFactory_FailedJobWithSkippedJournalAndCommittedReceipt_DoesNotMisindex()
    {
        var journal = new CustomCodeArtifactDescriptor
        {
            JobId = "gpu-fail-idx",
            Attempt = 1,
            Name = HarnessEvents.FileName,
            ObjectKey = "gp/custom-artifacts/gpu-fail-idx/a1/" + HarnessEvents.FileName,
            Provider = CloudStorageProvider.AwsS3,
            ContentType = "application/octet-stream",
            SizeBytes = 64,
            Sha256 = "1111",
            State = "available",
        };
        var committedOutput = journal with
        {
            Name = "partial.tif",
            ObjectKey = "gp/custom-artifacts/gpu-fail-idx/a1/partial.tif",
        };
        var committedSerialized = committedOutput.Serialize();

        var job = new ExecutionJobRecord
        {
            OperationId = "gpu-fail-idx",
            Status = ExecutionJobStatus.Failed,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Interrupted",
            ArtifactReferences = [journal.Serialize(), committedSerialized],
            CommittedEffectReferences = [committedSerialized],
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "gpu-pack",
                RuntimeProfile = RuntimeProfiles.GpuPack,
            },
        };

        var pkg = GeoprocessingResultPackageFactory.Create(job, new BuiltInProcessCatalog());
        pkg.Artifacts.Should().HaveCount(1);
        pkg.Artifacts[0].Label.Should().Be("partial");
    }

    [UnitTest]
    public async Task SearchStacCatalogTool_EnforcesRedirectRefusal_4MiBCap_SelfHrefAllowlist_UpstreamCloudFilter_AndSubpathUrl()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var gpuOptions = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOptions.CurrentValue.Returns(new GpuPacksOptions
        {
            Enabled = true,
            AllowedStacHosts = ["stac.example.test"],
            StacCatalogEndpoints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["custom-subpath"] = "https://stac.example.test/api/stac/v1",
            },
        });

        string? seenRequestUri = null;
        string? seenRequestBody = null;
        Func<HttpRequestMessage, HttpResponseMessage> responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                  "features": [
                    {
                      "id": "scene-1",
                      "collection": "sentinel-2-l2a",
                      "bbox": [-156.7, 20.85, -156.6, 20.92],
                      "properties": { "datetime": "2023-08-05T21:00:00Z", "eo:cloud_cover": 4.2 },
                      "links": [{ "rel": "self", "href": "https://stac.example.test/api/stac/v1/items/scene-1" }],
                      "assets": { "B04": {} }
                    },
                    {
                      "id": "scene-evil-href",
                      "collection": "sentinel-2-l2a",
                      "properties": { "datetime": "2023-08-06T21:00:00Z", "eo:cloud_cover": 1.0 },
                      "links": [{ "rel": "self", "href": "https://169.254.169.254/latest/meta-data/" }],
                      "assets": { "B04": {} }
                    }
                  ]
                }
                """,
                Encoding.UTF8,
                "application/json"),
        };

        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(SearchStacCatalogTool.HttpClientName).Returns(_ => new HttpClient(new DelegateHandler(req =>
        {
            seenRequestUri = req.RequestUri?.ToString();
            seenRequestBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return responder(req);
        })));

        var tool = new SearchStacCatalogTool(jobService, gpuOptions, httpFactory, NullLogger<SearchStacCatalogTool>.Instance);
        tool.Describe().OutputSchema.Should().NotBeNull();

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], "TestAuth")),
        };
        var args = JsonElement.Parse(
            """
            {
              "bbox": [-156.7, 20.85, -156.6, 20.92],
              "datetime": "2023-08-01T00:00:00Z/2023-08-15T00:00:00Z",
              "catalogId": "custom-subpath",
              "maxCloudCover": 12.5,
              "limit": 5
            }
            """);

        var result = await tool.InvokeAsync(httpContext, args, CancellationToken.None);
        result.IsError.Should().BeFalse();
        seenRequestUri.Should().Be("https://stac.example.test/api/stac/v1/search");
        seenRequestBody.Should().Contain("\"eo:cloud_cover\":{\"lte\":12.5}");

        var structured = result.StructuredContent!.Value;
        structured.GetProperty("catalogId").GetString().Should().Be("custom-subpath");
        var items = structured.GetProperty("items");
        items.GetArrayLength().Should().Be(2);
        items[0].GetProperty("selfHref").GetString().Should().Be("https://stac.example.test/api/stac/v1/items/scene-1");
        // Malicious IMDS selfHref is stripped to null (omitted by WhenWritingNull)!
        items[1].TryGetProperty("selfHref", out _).Should().BeFalse();

        // 302 redirect is refused
        responder = _ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://169.254.169.254/") },
        };
        await Assert.ThrowsAsync<StacCatalogRequestException>(() => tool.InvokeAsync(httpContext, args, CancellationToken.None));

        // > 4 MiB response body is refused
        responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[SearchStacCatalogTool.MaxResponseBytes + 1024]),
        };
        await Assert.ThrowsAsync<StacCatalogRequestException>(() => tool.InvokeAsync(httpContext, args, CancellationToken.None));

        // Disabled GpuPacksOptions fails with precondition failed
        gpuOptions.CurrentValue.Returns(new GpuPacksOptions { Enabled = false });
        await Assert.ThrowsAsync<GeoprocessingPreconditionFailedException>(() => tool.InvokeAsync(httpContext, args, CancellationToken.None));
    }

    [UnitTest]
    public async Task ExecutionAdmissionEvaluator_FailsClosedWhenOnlyGpuLimitsConfiguredAndStoreUnavailable()
    {
        var failingStore = Substitute.For<IExecutionJobStore>();
        failingStore.ListActiveAsync(Arg.Any<ExecutionJobKind?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ExecutionJobRecord>>(_ => throw new InvalidOperationException("db down"));

        var opts = Substitute.For<IOptionsMonitor<ExecutionAdmissionOptions>>();
        opts.CurrentValue.Returns(new ExecutionAdmissionOptions
        {
            Enabled = true,
            MaxConcurrentJobsGlobal = 0,
            MaxConcurrentJobsPerPartition = 0,
            MaxCostWeightPerPartition = 0,
            MaxConcurrentGpuJobsGlobal = 2,
            MaxConcurrentGpuJobsPerPartition = 1,
        });

        var evaluator = new ExecutionAdmissionEvaluator(
            opts,
            TimeProvider.System,
            NullLogger<ExecutionAdmissionEvaluator>.Instance,
            failingStore);

        var decision = await evaluator.EvaluateAsync(new ExecutionAdmissionRequest
        {
            JobKind = ExecutionJobKind.Geoprocessing,
            PartitionKey = "tenant-a",
            PrincipalId = "u1",
            IsGpuJob = true,
        });

        decision.Outcome.Should().Be(ExecutionAdmissionOutcome.Denied);
        decision.PolicyRef.Should().Contain("active-state-unavailable");
    }

    [UnitTest]
    public async Task ReleaseLockV2_StrictValidation_AndPackCatalogNonWildfireRegistrationAndGpServerTaskPublication()
    {
        // Reject v1 lock containing managedPack
        var v2 = CreateNonWildfirePackLock();
        var v1WithManagedPack = v2.ToIndentedJson().Replace(GpProcessReleaseLock.SchemaIdV2, GpProcessReleaseLock.SchemaId, StringComparison.Ordinal);
        Assert.Throws<GpProcessReleaseLockException>(() => GpProcessReleaseLock.Parse(v1WithManagedPack));

        // Reject shmMib > 16384
        var badShm = v2 with
        {
            ManagedPack = v2.ManagedPack! with
            {
                GpuResources = v2.ManagedPack.GpuResources with { ShmMib = 32768 },
            },
        };
        badShm.Validate().Should().Contain(e => e.Contains("shmMib", StringComparison.Ordinal));

        // Reject missing/unsafe weights.objectKey for broker-fetch
        var badWeightsKey = v2 with
        {
            ManagedPack = v2.ManagedPack! with
            {
                Weights = new GpReleaseWeights
                {
                    Strategy = "broker-fetch",
                    ModelId = "m1",
                    ArtifactId = "m1.ckpt",
                    Sha256 = ValidDigest,
                    ObjectKey = "../escape.ckpt",
                },
            },
        };
        badWeightsKey.Validate().Should().Contain(e => e.Contains("objectKey", StringComparison.Ordinal));

        // PackReleaseProcessCatalog registers non-wildfire pack with v2 declared parameters & GPServerTaskName
        var store = new InMemoryGpProcessReleaseStore();
        var pub = await store.PublishAsync(v2, "tester");
        var env = new GpProcessReleaseEnvironment
        {
            ServerContractVersion = 1,
            SupportedTargetKinds = ["aws-batch"],
            CustomCodeMayUseKubernetes = false,
            ReadyTargets = [new GpProcessBindingTarget { Kind = "aws-batch", Image = ValidImage, JobDefinitionArn = JobDefArn }],
        };
        var activated = await store.ActivateAsync(new GpProcessBindingActivation
        {
            Operation = "deploy",
            Process = "gpu-raster-ops",
            LockDigest = pub.Digest,
            ExpectedBindingVersion = 0,
            Actor = "tester",
            Targets = [new GpProcessBindingTargetIdentity { Kind = "aws-batch", JobDefinitionArn = JobDefArn }],
        }, env);
        activated.Activated.Should().BeTrue();

        var gpuOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOpts.CurrentValue.Returns(new GpuPacksOptions { Enabled = true });
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(FeatureCatalog.GpuGeoprocessingKey, true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, ""));

        var catalog = new PackReleaseProcessCatalog(store, gpuOpts, license);
        var def = catalog.GetProcess("honua.gpu.raster_ops");
        def.Should().NotBeNull();
        def!.Parameters.Select(p => p.Name).Should().BeEquivalentTo(["operation", "source", "aoi_geojson"]);
        def.OutputArtifactKinds.Should().BeEquivalentTo([ArtifactKind.Raster, ArtifactKind.Report]);
        def.GPServerTaskName.Should().Be("GpuRasterOps");

        // GPServer service info publishes GpServerTaskName in tasks[]
        var tasks = GPServerEndpoints.BuildPublishedTaskNames(catalog).ToArray();
        tasks.Should().Contain("GpuRasterOps");
    }

    [UnitTest]
    public async Task GeoprocessingJobTerminalCallback_RecordsTenantGpuComputeUsage()
    {
        var meter = new InMemoryTenantUsageMeter();
        var progressStore = Substitute.For<IUniversalProgressStore>();
        var execOpts = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        execOpts.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        var scopeFactory = Substitute.For<IServiceScopeFactory>();

        var callback = new GeoprocessingJobTerminalCallback(
            progressStore,
            new BuiltInProcessCatalog(),
            execOpts,
            resultPackageStore: null,
            scopeFactory,
            NullLogger<GeoprocessingJobTerminalCallback>.Instance,
            tenantUsageMeter: meter);

        var created = DateTimeOffset.UtcNow.AddSeconds(-42);
        var gpuJob = CreateManagedGpuJob("gpu-meter-1", attemptCount: 1) with
        {
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = created,
            CompletedAt = created.AddSeconds(42),
        };

        await callback.OnTerminalAsync(gpuJob, CancellationToken.None);

        var snapshots = meter.GpuSnapshot();
        snapshots.Should().ContainSingle();
        snapshots[0].TenantId.Should().Be("tenant-a");
        snapshots[0].JobCount.Should().Be(1);
        snapshots[0].TotalGpuSeconds.Should().BeApproximately(42.0, 0.5);
    }

    [UnitTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void InMemoryTenantUsageMeter_NonFiniteWallSeconds_DoesNotPoisonTotals(double badWallSeconds)
    {
        var meter = new InMemoryTenantUsageMeter();
        meter.RecordGpuCompute(new TenantGpuComputeUsage("tenant-a", "job-1", "gpu-pack", 1, 10.0, "Succeeded", 1));
        meter.RecordGpuCompute(new TenantGpuComputeUsage("tenant-a", "job-2", "gpu-pack", 2, badWallSeconds, "Succeeded", 1));

        var snapshot = meter.GpuSnapshot().Should().ContainSingle().Subject;
        snapshot.JobCount.Should().Be(2);
        double.IsFinite(snapshot.TotalGpuSeconds).Should().BeTrue();
        snapshot.TotalGpuSeconds.Should().Be(10.0);
    }

    [UnitTest]
    public async Task GeoprocessingJobService_EnforcesHeavyOperationConfirmation_WiresGpuCostWeight_AndRejectsGpuCountOnNonGpuJobs()
    {
        var store = new InMemoryGpProcessReleaseStore();
        var v2 = CreateNonWildfirePackLock() with
        {
            ManagedPack = CreateNonWildfirePackLock().ManagedPack! with
            {
                AdmissionLimits = new GpReleaseAdmissionLimits
                {
                    MaxAoiAreaKm2 = 500,
                    MaxEstimatedTiles = 256,
                    TileSizePx = 512,
                    PixelResolutionM = 10,
                    EstimatedSecondsPerTile = 10.0,
                    FixedStartupOverheadSeconds = 360.0, // > 6 GPU-minutes => exceeds 5.0 threshold!
                    RequiredStacItemCount = 0,
                },
            },
        };
        var pub = await store.PublishAsync(v2, "tester");
        await store.ActivateAsync(
            new GpProcessBindingActivation
            {
                Operation = "deploy",
                Process = "gpu-raster-ops",
                LockDigest = pub.Digest,
                ExpectedBindingVersion = 0,
                Actor = "tester",
                Targets = [new GpProcessBindingTargetIdentity { Kind = "aws-batch", JobDefinitionArn = JobDefArn }],
            },
            new GpProcessReleaseEnvironment
            {
                ServerContractVersion = 1,
                SupportedTargetKinds = ["aws-batch"],
                CustomCodeMayUseKubernetes = false,
                ReadyTargets = [new GpProcessBindingTarget { Kind = "aws-batch", Image = ValidImage, JobDefinitionArn = JobDefArn }],
            });

        var gpuOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOpts.CurrentValue.Returns(new GpuPacksOptions
        {
            Enabled = true,
            McpConfirmationThresholdGpuMinutes = 5.0,
        });
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(FeatureCatalog.GpuGeoprocessingKey, true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, ""));
        var packCatalog = new PackReleaseProcessCatalog(store, gpuOpts, license);
        var compositeCatalog = new CompositeProcessCatalog(new BuiltInProcessCatalog(), packCatalog);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var progressStore = Substitute.For<IUniversalProgressStore>();
        var authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        authEvaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Allowed()));
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        var execOpts = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        execOpts.CurrentValue.Returns(new GeoprocessingExecutorOptions());

        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ExecutionJobDefinition>>(
        [
            new ExecutionJobDefinition
            {
                WorkloadId = "gpu-pack-wl",
                WorkloadName = "GPU Pack",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                RuntimeProfile = RuntimeProfiles.GpuPack,
                ArtifactReference = ValidImage,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["batch.job_queue_arn"] = QueueArn,
                    [GpProcessReleaseAdmission.AwsBatchJobDefinitionParam] = JobDefArn,
                },
            },
        ]));

        var tokenIssuer = Substitute.For<IScopedJobTokenIssuer>();
        var artifactStorage = Substitute.For<ICloudFileStorage>();
        artifactStorage.Provider.Returns(CloudStorageProvider.AwsS3);

        var admissionOpts = Substitute.For<IOptionsMonitor<ExecutionAdmissionOptions>>();
        admissionOpts.CurrentValue.Returns(new ExecutionAdmissionOptions
        {
            Enabled = true,
            GpuCostWeightPerGpuMinute = 5.0, // Custom non-default weight (not hardcoded 2.0!)
            MaxConcurrentJobsGlobal = 50,
            MaxConcurrentJobsPerPartition = 10,
            MaxConcurrentGpuJobsGlobal = 4,
            MaxConcurrentGpuJobsPerPartition = 2,
            MaxCostWeightPerPartition = 500,
        });
        double? observedCostWeight = null;
        var admissionEvaluator = Substitute.For<IExecutionAdmissionEvaluator>();
        admissionEvaluator.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                observedCostWeight = call.ArgAt<ExecutionAdmissionRequest>(0).EstimatedCostWeight;
                return Task.FromResult(ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot()));
            });

        var mockBackend = Substitute.For<IBatchComputeBackend>();
        mockBackend.BackendName.Returns(AwsBatchComputeBackend.AdapterBackendName);
        mockBackend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        mockBackend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = "aws-batch-heavy-1",
                Message = "Submitted",
            }));

        var logger = NullLogger<GeoprocessingJobService>.Instance;
        var service = new GeoprocessingJobService(
            progressStore,
            [],
            compositeCatalog,
            new GeoprocessingJobAuthorizer(
                authEvaluator,
                approvalEvaluator,
                Honua.Core.Features.Authorization.NullOperatorScopeAuthorizer.Instance,
                NullLayerAccessAuthorizer.Instance,
                new GeoprocessingLayerAccessGuard(new HttpContextAccessor(), null, logger),
                new HttpContextAccessor(),
                logger),
            new GeoprocessingJobDispatcher(
                logger,
                execOpts,
                progressStore,
                jobQueue: null,
                workloadRegistry: workloadRegistry,
                backends: [mockBackend],
                admissionEvaluator: admissionEvaluator,
                new GeoprocessApprovalServices(null, null, null)),
            new CustomCodeJobSubmissionGate(logger, tokenIssuer, null, null, null, workloadRegistry, artifactStorage, packCatalog, license),
            new GeoprocessingJobArtifactService(logger, execOpts, compositeCatalog, null, null),
            logger,
            execOpts,
            jobStore: jobStore,
            gpuPacksOptions: gpuOpts,
            admissionOptions: admissionOpts);

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim("tenant_id", "t1")], "TestAuth"));
        var heavyPlan = new AnalysisPlan
        {
            PlanId = "heavy-gpu-pack",
            IntentId = "intent-heavy",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "honua.gpu.raster_ops",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["operation"] = "surface.hillshade",
                        ["source"] = "https://stac.example.test/dem.tif",
                        ["aoi_geojson"] = "[-156.685, 20.872, -156.675, 20.882]",
                    },
                },
            ],
        };

        // Bypass attempt without confirmation throws GeoprocessingApprovalRequiredException
        await Assert.ThrowsAsync<GeoprocessingApprovalRequiredException>(
            () => service.SubmitJobAsync(heavyPlan, null, principal));

        // Explicit confirmation succeeds and charges GpuCostWeightPerGpuMinute = 5.0 (approx 6.17 * 5 = ~30.85, > 20)
        var confirmedJob = await service.SubmitJobAsync(
            heavyPlan,
            null,
            principal,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GeoprocessingJobService.ConfirmHeavyOperationMetadataKey] = "true",
            });
        confirmedJob.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.GpuPack);
        observedCostWeight.Should().BeGreaterThan(25.0);
        confirmedJob.RetryPolicy.Should().NotBeNull();
        confirmedJob.RetryPolicy!.MaxAttempts.Should().Be(v2.ManagedPack!.GpuResources.MaxRetryAttempts);

        // Non-GPU job with gp.resource.gpu_count is rejected
        var nonGpuPlan = new AnalysisPlan
        {
            PlanId = "non-gpu-buffer",
            IntentId = "intent-buffer",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "geometry.buffer",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["geometry"] = "POINT(0 0)",
                        ["distance"] = "10",
                    },
                },
            ],
        };
        await Assert.ThrowsAsync<GeoprocessingValidationException>(() => service.SubmitJobAsync(
            nonGpuPlan,
            null,
            principal,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [GpResourceProfile.GpuCountRequestKey] = "1",
            }));
    }

    [UnitTest]
    public async Task OgcJobResults_ForOgcSubmittedGpuPackJob_ReturnsAbsoluteHrefsAndAllDeclaredOutputs()
    {
        var scarArtifact = new CustomCodeArtifactDescriptor
        {
            JobId = "ogc-gpu-1",
            Attempt = 1,
            Name = "burn_scars.parquet",
            ObjectKey = "gp/custom-artifacts/ogc-gpu-1/a1/burn_scars.parquet",
            Provider = CloudStorageProvider.AwsS3,
            ContentType = "application/octet-stream",
            SizeBytes = 1024,
            Sha256 = "aaaa",
            State = "available",
        };
        var rasterArtifact = scarArtifact with
        {
            Name = "burn_severity.tif",
            ObjectKey = "gp/custom-artifacts/ogc-gpu-1/a1/burn_severity.tif",
        };

        var job = new ExecutionJobRecord
        {
            OperationId = "ogc-gpu-1",
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = [rasterArtifact.Serialize(), scarArtifact.Serialize()],
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "nvidia.geonemo.wildfire_burn_impact",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ogc.responseMode"] = "document",
                    [ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds] = "FeatureLayer|Raster",
                    [$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}0"] = "outputFeatureLayer",
                    [$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}1"] = "outputRaster",
                },
            },
        };

        var pkg = GeoprocessingResultPackageFactory.Create(job, new BuiltInProcessCatalog());
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Public:BaseUrl"] = "https://geo.honua.test",
                })
                .Build())
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("geo.honua.test");
        httpContext.Response.Body = new MemoryStream();

        var result = Honua.Protocols.Ogc.Api.Processes.JobEndpoints.BuildResultsResponse(
            httpContext,
            NullLogger.Instance,
            job.OperationId,
            job,
            pkg);
        await result.ExecuteAsync(httpContext);

        httpContext.Response.StatusCode.Should().Be(200);
        httpContext.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(httpContext.Response.Body);
        var root = doc.RootElement;
        root.TryGetProperty("outputFeatureLayer", out var featOut).Should().BeTrue();
        featOut.GetProperty("href").GetString()
            .Should().Be("https://geo.honua.test/api/geoprocessing/jobs/ogc-gpu-1/custom-artifacts/burn_scars.parquet?attempt=1");
        root.TryGetProperty("outputRaster", out var rasterOut).Should().BeTrue();
        rasterOut.GetProperty("href").GetString()
            .Should().Be("https://geo.honua.test/api/geoprocessing/jobs/ogc-gpu-1/custom-artifacts/burn_severity.tif?attempt=1");
    }

    [UnitTest]
    public void McpSchemasAndViews_IncludeEoGpuOutputSchemasDryRunFieldsAndAnalyzeViewEntries()
    {
        McpToolOutputSchemas.DryRunOutputSchema.GetProperty("properties").TryGetProperty("estimatedTiles", out _).Should().BeTrue();
        McpToolOutputSchemas.DryRunOutputSchema.GetProperty("properties").TryGetProperty("estimatedGpuMinutes", out _).Should().BeTrue();
        McpToolOutputSchemas.DryRunOutputSchema.GetProperty("properties").TryGetProperty("requiresHeavyOperationConfirmation", out _).Should().BeTrue();
        McpToolOutputSchemas.StartProcessOutputSchema.GetProperty("oneOf").GetArrayLength().Should().Be(2);
        McpToolOutputSchemas.SearchStacOutputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().Contain(["endpointHost", "returned", "items"]);

        McpWorkflowViewCatalog.Analyze.FindStageIndex(SearchStacCatalogTool.ToolName).Should().BeGreaterThanOrEqualTo(0);
        McpWorkflowViewCatalog.Analyze.FindStageIndex(StartProcessTool.ToolName).Should().BeGreaterThanOrEqualTo(0);
    }

    [UnitTest]
    public async Task CapabilityRedemption_TransitionsQueuedToRunning_AndWeightsEndpointReturnsPresignedRedirectOrJson()
    {
        const string redemptionCode = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string jobToken = "honua-job-token-secret";
        const string weightsSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        var storedJob = CreateManagedGpuJob("gpu-b3-b4", attemptCount: 1) with
        {
            Status = ExecutionJobStatus.Queued,
            ProviderOperationId = "aws-batch-b3-b4",
            Spec = CreateManagedGpuJob("gpu-b3-b4", attemptCount: 1).Spec with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["env.HONUA_JOB_ID"] = "gpu-b3-b4",
                    ["env.HONUA_JOB_ATTEMPT"] = "1",
                    ["env.HONUA_JOB_START_DEADLINE"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [CustomCodeCapabilityRedemptionEndpoints.RedemptionCodeParameter] = redemptionCode,
                    [CustomCodeJobContract.JobTokenEnvParam] = jobToken,
                    [CustomCodeJobContract.WeightsArtifactParam] = "clay-v1.5.ckpt",
                    [CustomCodeJobContract.WeightsObjectKeyParam] = "models/clay/clay-v1.5.ckpt",
                    [CustomCodeJobContract.WeightsSha256Param] = weightsSha,
                },
            },
        };

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync("gpu-b3-b4", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<ExecutionJobRecord?>(storedJob));
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                storedJob = call.ArgAt<ExecutionJobRecord>(0);
                return Task.FromResult(true);
            });

        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.AwsS3);
        storage.GetPresignedUrlAsync("models/clay/clay-v1.5.ckpt", TimeSpan.FromSeconds(60), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("https://s3.us-west-2.amazonaws.com/honua-models/models/clay/clay-v1.5.ckpt?X-Amz-Signature=deadbeef"));

        var tokenIssuer = Substitute.For<IScopedJobTokenIssuer>();
        tokenIssuer.ValidateAsync(jobToken, "gpu-b3-b4", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ScopedJobTokenValidation?>(new ScopedJobTokenValidation(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "TestAuth")),
                "gpu-b3-b4",
                DateTimeOffset.UtcNow.AddMinutes(10))
            {
                Attempt = 1,
            }));

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(jobStore)
            .AddSingleton(storage)
            .BuildServiceProvider();

        // 1. B3: Redeem capability on Queued job -> atomically transitions Queued -> Running
        var redeemContext = new DefaultHttpContext { RequestServices = services };
        redeemContext.Request.Headers[CustomCodeCapabilityRedemptionEndpoints.CodeHeader] = redemptionCode;
        redeemContext.Response.Body = new MemoryStream();
        var redeemResult = await CustomCodeCapabilityRedemptionEndpoints.RedeemAsync("gpu-b3-b4", 1, redeemContext);
        await redeemResult.ExecuteAsync(redeemContext);

        redeemContext.Response.StatusCode.Should().Be(200);
        storedJob.Status.Should().Be(ExecutionJobStatus.Running);
        storedJob.Spec.Parameters.Should().NotContainKey(CustomCodeCapabilityRedemptionEndpoints.RedemptionCodeParameter);

        // 2. B4: Immediately fetch /weights -> 302 pre-signed S3 URL (no 409 startup race!)
        var redirectContext = new DefaultHttpContext { RequestServices = services };
        redirectContext.Request.Headers["X-Api-Key"] = jobToken;
        redirectContext.Response.Body = new MemoryStream();
        var redirectResult = await CustomCodeArtifactEndpoints.DownloadWeightsAsync("gpu-b3-b4", 1, "clay-v1.5.ckpt", redirectContext, tokenIssuer);
        await redirectResult.ExecuteAsync(redirectContext);

        redirectContext.Response.StatusCode.Should().Be(302);
        redirectContext.Response.Headers.Location.ToString().Should().StartWith("https://s3.us-west-2.amazonaws.com/honua-models/");
        redirectContext.Response.Headers["X-Honua-Expected-Sha256"].ToString().Should().Be(weightsSha);

        // 3. B4 JSON mode (?format=json) returns pre-signed URL JSON payload
        var jsonContext = new DefaultHttpContext { RequestServices = services };
        jsonContext.Request.Headers["X-Api-Key"] = jobToken;
        jsonContext.Request.QueryString = new QueryString("?format=json");
        jsonContext.Response.Body = new MemoryStream();
        var jsonResult = await CustomCodeArtifactEndpoints.DownloadWeightsAsync("gpu-b3-b4", 1, "clay-v1.5.ckpt", jsonContext, tokenIssuer);
        await jsonResult.ExecuteAsync(jsonContext);

        jsonContext.Response.StatusCode.Should().Be(200);
        jsonContext.Response.Body.Position = 0;
        using var jsonDoc = await JsonDocument.ParseAsync(jsonContext.Response.Body);
        jsonDoc.RootElement.GetProperty("url").GetString().Should().StartWith("https://s3.us-west-2.amazonaws.com/honua-models/");
        jsonDoc.RootElement.GetProperty("sha256").GetString().Should().Be(weightsSha);
        jsonDoc.RootElement.GetProperty("expiresInSeconds").GetInt32().Should().Be(60);
    }

    private static ExecutionJobRecord CreateManagedGpuJob(string opId, int attemptCount) => new()
    {
        OperationId = opId,
        Status = ExecutionJobStatus.Provisioning,
        AttemptCount = attemptCount,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo
        {
            CustomCodeOwnerScope = new CustomCodeOwnerScope("user-1", "tenant-a", [], [], []),
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.AwsBatch,
            Backend = AwsBatchComputeBackend.AdapterBackendName,
            WorkloadName = "nvidia.geonemo.wildfire_burn_impact",
            RuntimeProfile = RuntimeProfiles.GpuPack,
            Artifact = ValidImage,
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["batch.job_queue_arn"] = QueueArn,
                ["batch.job_definition_arn"] = JobDefArn,
                ["batch.gpu_count"] = "1",
                ["batch.retry_attempts"] = "2",
            },
        },
    };

    private static Dictionary<string, string> Merge(
        IReadOnlyDictionary<string, string> original,
        IReadOnlyDictionary<string, string> updates)
    {
        var merged = new Dictionary<string, string>(original, StringComparer.Ordinal);
        foreach (var (k, v) in updates) merged[k] = v;
        return merged;
    }

    private static JobDefinition CreateHardenedGpuJobDefinition() => new()
    {
        JobDefinitionArn = JobDefArn,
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

    private static GpProcessReleaseLock CreateNonWildfirePackLock() => new()
    {
        Process = new GpReleaseProcess
        {
            Name = "gpu-raster-ops",
            Version = "0.2.0",
            Runtime = "python",
            Entrypoint = "packs.gpu_raster_ops.tool:execute",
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
            DescriptorPath = "packs/gpu_raster_ops/pack.yaml",
        },
        DependencyLock = new GpReleaseFileDigest { Path = "requirements.lock", Sha256 = ValidDigest },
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
                JobDefinitionName = "honua-gpu",
            },
        ],
        Compatibility = new GpReleaseCompatibility
        {
            ServerContractVersion = new GpReleaseContractWindow { Minimum = 1, Maximum = 1 },
        },
        Artifacts = [new GpReleaseArtifact { Name = "hillshade.tif", Sha256 = ValidDigest, SizeBytes = 1024 }],
        ValidationReceipts = [new GpReleaseValidationReceipt { Name = "gpu-smoke", Sha256 = ValidDigest, Status = "pass" }],
        GeneratedAt = "2026-12-11T00:00:00Z",
        ManagedPack = new GpReleaseManagedPack
        {
            ExecutionMode = GpReleaseManagedPack.BakedPackMode,
            RuntimeProfile = RuntimeProfiles.GpuPack,
            GpuResources = new GpReleaseGpuResources(),
            AdmissionLimits = new GpReleaseAdmissionLimits { RequiredStacItemCount = 0 },
            ProtocolMetadata = new GpReleaseProtocolMetadata
            {
                OgcProcessId = "honua.gpu.raster_ops",
                GpServerTaskName = "GpuRasterOps",
                Title = "GPU Raster Ops",
                Parameters =
                [
                    new GpReleaseParameterSpec { Name = "operation", Required = true, ValueType = "Text" },
                    new GpReleaseParameterSpec { Name = "source", Required = true, ValueType = "Text" },
                    new GpReleaseParameterSpec { Name = "aoi_geojson", Required = false, ValueType = "Text" },
                ],
                OutputArtifactKinds = ["Raster", "Report"],
            },
        },
    };

    [UnitTest]
    public async Task PackReleaseProcessCatalog_BackgroundRefreshFailure_LogsWarningAndPreservesSnapshot()
    {
        var lockDoc = CreateNonWildfirePackLock();
        var binding = new GpProcessBinding
        {
            Process = lockDoc.Process.Name,
            LockDigest = lockDoc.Digest,
            BindingVersion = 1,
            Operation = "deploy",
            ActivatedBy = "tester",
            ActivatedAt = DateTimeOffset.UtcNow,
            Targets = [new GpProcessBindingTarget { Kind = "aws-batch", Image = ValidImage, JobDefinitionArn = JobDefArn }],
        };
        var release = new GpProcessReleaseRecord
        {
            Digest = lockDoc.Digest,
            Lock = lockDoc,
            PublishedBy = "tester",
            PublishedAt = DateTimeOffset.UtcNow,
        };

        var shouldFail = false;
        var expectedError = new InvalidOperationException("release store outage");
        var store = Substitute.For<IGpProcessReleaseStore>();
        store.ListBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                if (shouldFail)
                {
                    throw expectedError;
                }

                return (IReadOnlyList<GpProcessBinding>)[binding];
            });
        store.GetReleaseAsync(lockDoc.Digest, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                return (GpProcessReleaseRecord?)release;
            });

        var gpuOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOpts.CurrentValue.Returns(new GpuPacksOptions { Enabled = true });
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(FeatureCatalog.GpuGeoprocessingKey, true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, ""));

        var logger = new SignaledWarningLogger<PackReleaseProcessCatalog>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));
        var catalog = new PackReleaseProcessCatalog(store, gpuOpts, license, logger) { Clock = clock };

        await catalog.RefreshAsync();
        catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();

        shouldFail = true;
        clock.Advance(TimeSpan.FromSeconds(20));

        // Triggers background refresh while returning the preserved snapshot.
        var preserved = catalog.GetProcess("honua.gpu.raster_ops");
        preserved.Should().NotBeNull();

        var logged = await logger.Logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
        logged.Level.Should().Be(LogLevel.Warning);
        logged.Exception.Should().BeSameAs(expectedError);
        catalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
    }

    [UnitTest]
    public async Task PackReleaseProcessCatalogWarmupService_PopulatesDurableCatalogAndSkipsWhenDisabled()
    {
        var lockDoc = CreateNonWildfirePackLock();
        var binding = new GpProcessBinding
        {
            Process = lockDoc.Process.Name,
            LockDigest = lockDoc.Digest,
            BindingVersion = 1,
            Operation = "deploy",
            ActivatedBy = "tester",
            ActivatedAt = DateTimeOffset.UtcNow,
            Targets = [new GpProcessBindingTarget { Kind = "aws-batch", Image = ValidImage, JobDefinitionArn = JobDefArn }],
        };
        var release = new GpProcessReleaseRecord
        {
            Digest = lockDoc.Digest,
            Lock = lockDoc,
            PublishedBy = "tester",
            PublishedAt = DateTimeOffset.UtcNow,
        };

        var store = Substitute.For<IGpProcessReleaseStore>();
        store.ListBindingsAsync(Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                return (IReadOnlyList<GpProcessBinding>)[binding];
            });
        store.GetReleaseAsync(lockDoc.Digest, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                return (GpProcessReleaseRecord?)release;
            });

        var disabledOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        disabledOpts.CurrentValue.Returns(new GpuPacksOptions { Enabled = false });
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(FeatureCatalog.GpuGeoprocessingKey, true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, ""));

        var disabledCatalog = new PackReleaseProcessCatalog(store, disabledOpts, license);
        var disabledWarmup = new PackReleaseProcessCatalogWarmupService(
            disabledCatalog, NullLogger<PackReleaseProcessCatalogWarmupService>.Instance);
        await disabledWarmup.StartAsync(CancellationToken.None);
        await store.DidNotReceive().ListBindingsAsync(Arg.Any<CancellationToken>());

        var enabledOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        enabledOpts.CurrentValue.Returns(new GpuPacksOptions { Enabled = true });
        var enabledCatalog = new PackReleaseProcessCatalog(store, enabledOpts, license);
        var warmup = new PackReleaseProcessCatalogWarmupService(
            enabledCatalog, NullLogger<PackReleaseProcessCatalogWarmupService>.Instance);

        await warmup.StartAsync(CancellationToken.None);
        enabledCatalog.GetProcess("honua.gpu.raster_ops").Should().NotBeNull();
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class SignaledWarningLogger<T> : ILogger<T>
    {
        public TaskCompletionSource<(LogLevel Level, Exception? Exception)> Logged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Logged.TrySetResult((logLevel, exception));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
