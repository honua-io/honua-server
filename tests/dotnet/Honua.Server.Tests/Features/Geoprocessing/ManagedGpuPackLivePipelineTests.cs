// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Batch;
using Amazon.Batch.Model;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Geoprocessing.Release;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Tests.Features.OperationsToolset;
using Honua.TestKit;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Features.Geoprocessing;

/// <summary>
/// Live end-to-end verification of a compact 1-tile Lahaina 2023 wildfire burn-impact scenario
/// across all three Honua GP protocol surfaces (MCP, OGC API Processes, GeoServices GPServer),
/// the real capability-redemption + weights + artifact broker HTTP endpoints, and the real Python
/// <c>honua_customcode_harness</c> running in <c>CUSTOMCODE_SOURCE_MODE=baked</c> against
/// live Element 84 Earth Search Sentinel-2 L2A COGs.
/// </summary>
[Trait("Category", "Live")]
public sealed class ManagedGpuPackLivePipelineTests(ITestOutputHelper output)
{
    private const string ReleaseProcessName = "wildfire-burn-impact";
    private const string ProcessId = "nvidia.geonemo.wildfire_burn_impact";
    private const string GpServerTaskName = "WildfireBurnImpact";
    private const string WorkerImage =
        "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:7a39022ccdea2c2902e59e740aee4c6e4349de7082b7fd3fba417185e8b936ee";
    private const string JobDefArn =
        "arn:aws:batch:us-west-2:123456789012:job-definition/honua-geonemo-wildfire-v2:1";
    // Compact ~1 km x 1 km Lahaina Front Street waterfront slice (single 512x512 tile) for fast live runs.
    private const string LahainaAoiJson =
        """{"type":"Polygon","coordinates":[[[-156.685,20.872],[-156.675,20.872],[-156.675,20.882],[-156.685,20.882],[-156.685,20.872]]]}""";

    [Fact]
    public async Task LahainaWildfireScenario_ExecutesEndToEnd_AcrossMcpOgcGpServerAndBakedHarness()
    {
        var repoRoot = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../.."));
        var packsRoot = Environment.GetEnvironmentVariable("HONUA_NVIDIA_PACKS_ROOT");
        if (string.IsNullOrWhiteSpace(packsRoot))
        {
            var siblingPacks = Path.GetFullPath(Path.Join(repoRoot, "..", "honua-nvidia-packs"));
            var worktreeParentPacks = Path.GetFullPath(Path.Join(repoRoot, "..", "..", "honua-nvidia-packs"));
            packsRoot = Directory.Exists(siblingPacks) ? siblingPacks : worktreeParentPacks;
        }
        var pythonBin = Environment.GetEnvironmentVariable("HONUA_NVIDIA_PACKS_PYTHON")
            ?? Path.Join(packsRoot, ".venv", "bin", "python");
        var harnessRoot = Path.Join(repoRoot, "docker", "worker-customcode-python", "harness");
        File.Exists(pythonBin).Should().BeTrue($"expected live venv python at {pythonBin}");
        Directory.Exists(packsRoot).Should().BeTrue($"expected packs root at {packsRoot}");
        Directory.Exists(harnessRoot).Should().BeTrue($"expected harness root at {harnessRoot}");

        // Prepare a deterministic weights blob in the broker's cloud storage and pin its SHA-256
        // in the v2 release lock so the live harness fetches & verifies it via /attempts/1/weights/{id}.
        var weightsBytes = Encoding.UTF8.GetBytes("honua-live-pipeline-weights-probe-payload-v1");
        var weightsSha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(weightsBytes));
        var weightsObjectKey = "models/clay/clay-v1.5.ckpt";

        var objects = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [weightsObjectKey] = weightsBytes,
        };
        var batchSubmissions = new ConcurrentQueue<AwsBatchJobSubmission>();

        var cloudStorage = CreateInMemoryCloudStorage(objects);
        var tokenIssuer = new ScopedJobTokenIssuer(
            new InMemorySecurityTokenStore(),
            NullLogger<ScopedJobTokenIssuer>.Instance);
        var releaseStore = new InMemoryGpProcessReleaseStore();

        var v2Lock = BuildLahainaV2Lock(weightsSha256, weightsObjectKey);
        var published = await releaseStore.PublishAsync(v2Lock, "live-pipeline-test");
        var activation = await releaseStore.ActivateAsync(
            new GpProcessBindingActivation
            {
                Operation = "deploy",
                Process = ReleaseProcessName,
                LockDigest = published.Digest,
                ExpectedBindingVersion = 0,
                Actor = "live-pipeline-test",
                Targets =
                [
                    new GpProcessBindingTargetIdentity
                    {
                        Kind = "aws-batch",
                        JobDefinitionArn = JobDefArn,
                    },
                ],
            },
            new GpProcessReleaseEnvironment
            {
                ServerContractVersion = 1,
                SupportedTargetKinds = ["aws-batch"],
                CustomCodeMayUseKubernetes = false,
                ReadyTargets =
                [
                    new GpProcessBindingTarget
                    {
                        Kind = "aws-batch",
                        Image = WorkerImage,
                        JobDefinitionArn = JobDefArn,
                    },
                ],
            });
        activation.Activated.Should().BeTrue(string.Join("; ", activation.Details));

        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new ExecutionJobDefinition
            {
                WorkloadId = "gpu-nvidia-wildfire",
                WorkloadName = "NVIDIA GeoNeMo Wildfire GPU",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                RuntimeProfile = RuntimeProfiles.GpuPack,
                ArtifactReference = WorkerImage,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["batch.job_queue_arn"] = "arn:aws:batch:us-west-2:123456789012:job-queue/honua-geonemo-gpu-queue",
                    [GpProcessReleaseAdmission.AwsBatchJobDefinitionParam] = JobDefArn,
                },
            },
        ]);

        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.SubmitJobAsync(
                Arg.Any<AwsBatchJobSubmission>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var submission = call.ArgAt<AwsBatchJobSubmission>(0);
                // Enforce the production credential-free EC2 GPU validator against a hardened definition.
                AwsSdkBatchJobClient.ValidateCredentialFreeGpuDefinition(
                    CreateHardenedGpuJobDefinition(),
                    submission.EnvironmentOverrides,
                    submission.ExpectedGpuCount ?? submission.GpuCount ?? 1);
                batchSubmissions.Enqueue(submission);
                return Task.FromResult(new AwsBatchSubmitResult
                {
                    JobId = "aws-batch-" + Guid.NewGuid().ToString("N")[..10],
                    JobName = submission.JobName,
                    JobArn = "arn:aws:batch:us-west-2:123456789012:job/live-test",
                });
            });

        // Reserve a free loopback port so the real Python harness subprocess can talk HTTP
        // directly to Honua.Server's live /redeem, /weights, and /custom-artifacts endpoints.
        var loopbackPort = ReserveFreePort();
        var loopbackBaseUrl = $"http://127.0.0.1:{loopbackPort}";

        await using var fixture = new WebAppFixture()
            .WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Public:BaseUrl", "http://localhost");
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
                builder.UseSetting("Features:GpuPacks:Enabled", "true");
                builder.UseSetting("Features:GpuPacks:AllowedStacHosts:0", "earth-search.aws.element84.com");
                builder.UseSetting("Features:GpuPacks:AllowedStacHosts:1", "sentinel-cogs.s3.us-west-2.amazonaws.com");
                builder.UseSetting("Features:GpuPacks:AllowedStacHosts:2", "demo.honua.io");
                builder.UseSetting("Geoprocessing:CustomCode:ApiBaseUrl", loopbackBaseUrl);
            })
            .ConfigureServices(services =>
            {
                services.PostConfigure<AwsBatchExecutionOptions>(o => o.CustomCodeMaxQueueWaitSeconds = 300);
                services.PostConfigure<ExecutionAdmissionOptions>(o =>
                {
                    o.MaxConcurrentGpuJobsPerPartition = 4;
                    o.MaxConcurrentGpuJobsGlobal = 8;
                });
                services.RemoveAll<ILicenseEntitlementService>();
                services.AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro));
                services.RemoveAll<IGpProcessReleaseStore>();
                services.AddSingleton<IGpProcessReleaseStore>(releaseStore);
                services.RemoveAll<ICloudFileStorage>();
                services.AddSingleton(cloudStorage);
                services.RemoveAll<IScopedJobTokenIssuer>();
                services.AddSingleton<IScopedJobTokenIssuer>(tokenIssuer);
                services.RemoveAll<IExecutionJobDefinitionRegistry>();
                services.AddSingleton(workloadRegistry);
                services.RemoveAll<IAwsBatchJobClient>();
                services.AddSingleton(batchClient);
            });

        await fixture.InitializeAsync();
        await fixture.Postgres.DataSource.ClearJobSubstrateAsync();
        using var admin = fixture.CreateAdminClient();
        using var agent = await HumanApprovedOperation.CreateProposerClientAsync(fixture);
        using var brokerForwardClient = fixture.CreateClient();
        await using var proxy = LoopbackTestServerProxy.Start(loopbackPort, brokerForwardClient);

        // =========================================================================
        // 1. LIVE MCP PIPELINE (with real ADR-0064 proposal + human approval gate)
        // =========================================================================
        var mcp = new McpJsonRpcClient(agent);

        // 1a. Read embedded operating skill via skill://
        var skillResponse = await SendMcpRawAsync(agent, "resources/read", new
        {
            uri = "skill://honua-wildfire-burn-impact/SKILL.md",
        });
        var skillText = skillResponse.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
        skillText.Should().Contain("honua_search_stac").And.Contain("honua_start_process");
        output.WriteLine($"[MCP] Read skill://honua-wildfire-burn-impact/SKILL.md ({skillText.Length} chars)");

        // 1b. Live Element 84 Earth Search STAC search for compact Lahaina Aug 2023 Sentinel-2 L2A
        var stacResult = await mcp.CallToolAsync("honua_search_stac", JsonElement.Parse("""
            {
              "catalogId": "earth-search.aws.element84.com",
              "collections": ["sentinel-2-l2a"],
              "bbox": [-156.685, 20.872, -156.675, 20.882],
              "datetime": "2023-08-01T00:00:00Z/2023-08-15T23:59:59Z",
              "maxCloudCover": 30,
              "limit": 10
            }
            """));
        var stacItems = stacResult.GetProperty("items").EnumerateArray().ToArray();
        stacItems.Length.Should().BeGreaterThanOrEqualTo(2, "Earth Search has pre- and post-fire Aug 2023 Lahaina Sentinel-2 scenes");
        var preItem = stacItems.First(i => i.GetProperty("id").GetString()!.Contains("20230803", StringComparison.Ordinal));
        var postItem = stacItems.First(i => i.GetProperty("id").GetString()!.Contains("20230813", StringComparison.Ordinal));
        var preStacUrl = preItem.GetProperty("selfHref").GetString()!;
        var postStacUrl = postItem.GetProperty("selfHref").GetString()!;
        output.WriteLine($"[MCP] Live honua_search_stac returned {stacItems.Length} Lahaina scenes: pre={preItem.GetProperty("id").GetString()}, post={postItem.GetProperty("id").GetString()}");

        // 1c. Dry-run estimate (tiles + GPU minutes)
        var dryRun = await mcp.CallToolAsync("honua_dry_run_plan", JsonElement.Parse($$"""
            {
              "plan": {
                "planId": "lahaina-dry-run",
                "steps": [{
                  "stepId": "burn",
                  "kind": "Geoprocess",
                  "processId": "{{ProcessId}}",
                  "inputs": {
                    "aoi_geojson": {{JsonSerializer.Serialize(LahainaAoiJson)}},
                    "pre_stac_item_url": "{{preStacUrl}}",
                    "post_stac_item_url": "{{postStacUrl}}",
                    "confidence_threshold": "0.70"
                  }
                }],
                "outputs": ["FeatureLayer", "Raster"]
              }
            }
            """));
        dryRun.GetProperty("estimatedTiles").GetInt32().Should().Be(1, "compact ~1 km x 1 km AOI fits in a single 512x512 tile");
        dryRun.GetProperty("estimatedGpuMinutes").GetDouble().Should().BeGreaterThan(0);
        output.WriteLine($"[MCP] honua_dry_run_plan: estimatedTiles={dryRun.GetProperty("estimatedTiles").GetInt32()}, estimatedGpuMinutes={dryRun.GetProperty("estimatedGpuMinutes").GetDouble():F2}");

        // 1d. Verify resourceHints is rejected on honua_start_process
        var badStart = await SendMcpRawAsync(agent, "tools/call", new
        {
            name = "honua_start_process",
            arguments = JsonElement.Parse($$"""
                {
                  "processId": "{{ProcessId}}",
                  "inputs": {"aoi_geojson": {{JsonSerializer.Serialize(LahainaAoiJson)}}},
                  "resourceHints": {"gpuCount": 8, "timeoutSeconds": 86400}
                }
                """),
        });
        badStart.GetProperty("result").GetProperty("isError").GetBoolean().Should().BeTrue("resourceHints must be rejected");
        output.WriteLine("[MCP] honua_start_process correctly rejected caller resourceHints");

        // 1e. Propose & human-approve live Lahaina job via honua_start_process (ADR-0064)
        var mcpProposal = await mcp.CallToolAsync("honua_start_process", JsonElement.Parse($$"""
            {
              "processId": "{{ProcessId}}",
              "inputs": {
                "aoi_geojson": {{JsonSerializer.Serialize(LahainaAoiJson)}},
                "pre_stac_item_url": "{{preStacUrl}}",
                "post_stac_item_url": "{{postStacUrl}}",
                "confidence_threshold": "0.70"
              },
              "idempotencyKey": "lahaina-mcp-live-1"
            }
            """));
        AgentJourneyAssertions.ShouldBeProposal(mcpProposal);
        var proposalId = mcpProposal.GetProperty("proposalId").GetString()!;
        var approvalStatus = await HumanApprovedOperation.ApproveAsync(fixture, proposalId);
        approvalStatus.Should().BeOneOf("Submitted", "Succeeded");
        var mcpJobId = await mcp.ReadApprovedJobIdAsync(proposalId);
        mcpJobId.Should().NotBeNullOrWhiteSpace();
        batchSubmissions.TryDequeue(out var mcpBatchSubmission).Should().BeTrue();
        mcpBatchSubmission!.IsolationMode.Should().Be(BatchIsolationMode.CredentialFreeManagedGpu);
        mcpBatchSubmission.GpuCount.Should().Be(1);
        mcpBatchSubmission.RetryAttempts.Should().Be(2);
        mcpBatchSubmission.EnvironmentOverrides.Should().NotContain(e => e.Name == "HONUA_JOB_TOKEN");
        mcpBatchSubmission.EnvironmentOverrides.Should().NotContain(e => e.Name == "HONUA_MODEL_WEIGHTS_URL");
        mcpBatchSubmission.EnvironmentOverrides.Should().Contain(e => e.Name == "HONUA_JOB_REDEMPTION_CODE");
        mcpBatchSubmission.EnvironmentOverrides.Should().Contain(e => e.Name == "HONUA_BASE_URL" && e.Value == loopbackBaseUrl);
        mcpBatchSubmission.EnvironmentOverrides.Should().Contain(e => e.Name == "CUSTOMCODE_SOURCE_MODE" && e.Value == "baked");
        output.WriteLine($"[MCP] honua_start_process approved proposalId={proposalId} -> jobId={mcpJobId} -> Batch IsolationMode={mcpBatchSubmission.IsolationMode}, overrides={mcpBatchSubmission.EnvironmentOverrides.Count}");

        // =========================================================================
        // 2. LIVE OGC API PROCESSES PIPELINE
        // =========================================================================
        using var ogcDesc = await admin.GetAsync($"/ogc/processes/processes/{ProcessId}");
        ogcDesc.StatusCode.Should().Be(HttpStatusCode.OK, await ogcDesc.Content.ReadAsStringAsync());

        using var ogcExecReq = new HttpRequestMessage(HttpMethod.Post, $"/ogc/processes/processes/{ProcessId}/execution");
        ogcExecReq.Headers.TryAddWithoutValidation("Prefer", "respond-async");
        ogcExecReq.Content = new StringContent($$"""
            {
              "inputs": {
                "aoi_geojson": {{JsonSerializer.Serialize(LahainaAoiJson)}},
                "pre_stac_item_url": "{{preStacUrl}}",
                "post_stac_item_url": "{{postStacUrl}}",
                "confidence_threshold": "0.70"
              }
            }
            """, Encoding.UTF8, "application/json");
        using var ogcExecResp = await admin.SendAsync(ogcExecReq);
        ogcExecResp.StatusCode.Should().Be(HttpStatusCode.Created, await ogcExecResp.Content.ReadAsStringAsync());
        using var ogcDoc = JsonDocument.Parse(await ogcExecResp.Content.ReadAsStringAsync());
        var ogcJobId = ogcDoc.RootElement.GetProperty("jobID").GetString()!;
        batchSubmissions.TryDequeue(out var ogcBatchSubmission).Should().BeTrue();
        ogcBatchSubmission!.IsolationMode.Should().Be(BatchIsolationMode.CredentialFreeManagedGpu);
        output.WriteLine($"[OGC] POST /ogc/processes/processes/{ProcessId}/execution -> 201 Created, jobID={ogcJobId}");

        // =========================================================================
        // 3. LIVE GEOSERVICES GPSERVER PIPELINE
        // =========================================================================
        const string gpServiceId = WebAppFixture.TestServiceId;
        using var gpDesc = await admin.GetAsync($"/rest/services/{gpServiceId}/GPServer/{GpServerTaskName}?f=json");
        var gpDescBody = await gpDesc.Content.ReadAsStringAsync();
        gpDesc.StatusCode.Should().Be(HttpStatusCode.OK, gpDescBody);
        gpDescBody.Should().NotContain("\"error\"", gpDescBody);

        using var gpSubmitContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["aoi_geojson"] = LahainaAoiJson,
            ["pre_stac_item_url"] = preStacUrl,
            ["post_stac_item_url"] = postStacUrl,
            ["confidence_threshold"] = "0.70",
        });
        using var gpSubmitResp = await admin.PostAsync($"/rest/services/{gpServiceId}/GPServer/{GpServerTaskName}/submitJob", gpSubmitContent);
        var gpSubmitBody = await gpSubmitResp.Content.ReadAsStringAsync();
        gpSubmitResp.StatusCode.Should().Be(HttpStatusCode.OK, gpSubmitBody);
        gpSubmitBody.Should().NotContain("\"error\"", gpSubmitBody);
        using var gpDoc = JsonDocument.Parse(gpSubmitBody);
        var gpJobId = gpDoc.RootElement.GetProperty("jobId").GetString()!;
        batchSubmissions.TryDequeue(out var gpBatchSubmission).Should().BeTrue();
        gpBatchSubmission!.IsolationMode.Should().Be(BatchIsolationMode.CredentialFreeManagedGpu);
        output.WriteLine($"[GPServer] POST /rest/services/{gpServiceId}/GPServer/{GpServerTaskName}/submitJob -> 200 OK, jobId={gpJobId}");

        // =========================================================================
        // 4. LIVE PYTHON honua_customcode_harness EXECUTION (CUSTOMCODE_SOURCE_MODE=baked)
        // =========================================================================
        var liveJobStore = fixture.Services.GetRequiredService<IExecutionJobStore>();
        var runningMcpJob = (await liveJobStore.GetAsync(mcpJobId))!;
        runningMcpJob.Should().NotBeNull();
        await liveJobStore.SetAsync(runningMcpJob with
        {
            Status = ExecutionJobStatus.Running,
            AttemptCount = Math.Max(1, runningMcpJob.AttemptCount),
            CurrentPhase = "Running",
        });

        var tempRunDir = Path.Join(Path.GetTempPath(), "honua-live-pipeline-" + Guid.NewGuid().ToString("N")[..8]);
        var modelsDir = Path.Join(tempRunDir, "models");
        var workDir = Path.Join(tempRunDir, "out");
        Directory.CreateDirectory(modelsDir);
        Directory.CreateDirectory(workDir);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonBin,
                Arguments = "-m honua_customcode_harness",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var key in psi.Environment.Keys
                         .Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)
                             || k.StartsWith("AZURE_", StringComparison.OrdinalIgnoreCase)
                             || k.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase)
                             || k.Equals("CLOUDSDK_CONFIG", StringComparison.OrdinalIgnoreCase))
                         .ToArray())
            {
                psi.Environment.Remove(key);
            }

            psi.Environment["PYTHONPATH"] = harnessRoot;
            psi.Environment["HONUA_BAKED_PACK_ROOT"] = packsRoot;
            psi.Environment["HONUA_MODELS_DIR"] = modelsDir;
            psi.Environment["HONUA_CUSTOMCODE_WORKDIR"] = workDir;
            psi.Environment["AWS_NO_SIGN_REQUEST"] = "YES";
            psi.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
            foreach (var env in mcpBatchSubmission.EnvironmentOverrides)
            {
                psi.Environment[env.Name] = env.Value;
            }

            using var proc = Process.Start(psi)!;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            output.WriteLine($"[Harness] ExitCode={proc.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout)) output.WriteLine($"[Harness stdout]\n{stdout}");
            if (!string.IsNullOrWhiteSpace(stderr)) output.WriteLine($"[Harness stderr]\n{stderr}");
            proc.ExitCode.Should().Be(0, $"honua_customcode_harness failed:\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

            File.Exists(Path.Join(modelsDir, "clay-v1.5.ckpt")).Should().BeTrue("weights must be fetched via broker /weights endpoint");
        }
        finally
        {
            if (Directory.Exists(tempRunDir))
            {
                Directory.Delete(tempRunDir, recursive: true);
            }
        }

        // Re-read MCP job (now carrying the uploaded custom-code artifact receipts) and transition to Succeeded
        var completedMcpJob = (await liveJobStore.GetAsync(mcpJobId))!;
        await liveJobStore.SetAsync(completedMcpJob with
        {
            Status = ExecutionJobStatus.Succeeded,
            CurrentPhase = "Succeeded",
            CompletedAt = DateTimeOffset.UtcNow,
        });

        // =========================================================================
        // 5. LIVE RESULT PROJECTION VERIFICATION (MCP + OGC + GPServer)
        // =========================================================================
        var uploadedArtifacts = completedMcpJob.ArtifactReferences;
        output.WriteLine($"[Broker] Uploaded {uploadedArtifacts.Count} immutable custom-code receipts to Honua.Server");
        uploadedArtifacts.Count.Should().BeGreaterThanOrEqualTo(7, "6 Lahaina pack outputs + honua-events.v1.jsonl");

        // 5a. MCP honua://jobs/{jobId}/results
        var mcpResults = await mcp.ReadResourceAsync($"honua://jobs/{mcpJobId}/results");
        var mcpArtifacts = mcpResults.GetProperty("artifacts").EnumerateArray().ToArray();
        mcpArtifacts.Should().HaveCount(6, "internal honua-events.v1.jsonl must be excluded from user results");
        mcpArtifacts.Select(a => a.GetProperty("uri").GetString()!).Should()
            .NotContain(u => u.Contains("honua-events.v1.jsonl", StringComparison.Ordinal));
        var mcpProv = mcpResults.GetProperty("provenance");
        mcpProv.GetProperty("releaseLockDigest").GetString().Should().Be(published.Digest);
        mcpProv.GetProperty("runtimeImageDigest").GetString().Should().Be("sha256:7a39022ccdea2c2902e59e740aee4c6e4349de7082b7fd3fba417185e8b936ee");
        mcpProv.GetProperty("weightsSha256").GetString().Should().Be(weightsSha256);
        output.WriteLine($"[MCP] honua://jobs/{mcpJobId}/results projected {mcpArtifacts.Length} artifacts with server-stamped provenance");

        // 5b. OGC /ogc/processes/jobs/{jobId}/results (using owning principal)
        using var ogcResultsResp = await agent.GetAsync($"/ogc/processes/jobs/{mcpJobId}/results");
        ogcResultsResp.StatusCode.Should().Be(HttpStatusCode.OK, await ogcResultsResp.Content.ReadAsStringAsync());
        var ogcResultsJson = await ogcResultsResp.Content.ReadAsStringAsync();
        ogcResultsJson.Should().Contain("burn_scars.parquet").And.Contain("burn_severity_preview.tif");
        ogcResultsJson.Should().NotContain("honua-events.v1.jsonl");
        output.WriteLine($"[OGC] GET /ogc/processes/jobs/{mcpJobId}/results -> 200 OK ({ogcResultsJson.Length} bytes)");

        // 5c. GPServer /rest/services/{gpServiceId}/GPServer/{task}/jobs/{gpJobId}?f=json
        var completedGpJob = (await liveJobStore.GetAsync(gpJobId))!;
        await liveJobStore.SetAsync(completedGpJob with
        {
            Status = ExecutionJobStatus.Succeeded,
            CurrentPhase = "Succeeded",
            CompletedAt = DateTimeOffset.UtcNow,
        });
        using var gpStatusResp = await admin.GetAsync($"/rest/services/{gpServiceId}/GPServer/{GpServerTaskName}/jobs/{gpJobId}?f=json");
        gpStatusResp.StatusCode.Should().Be(HttpStatusCode.OK, await gpStatusResp.Content.ReadAsStringAsync());
        var gpStatusJson = await gpStatusResp.Content.ReadAsStringAsync();
        gpStatusJson.Should().Contain("esriJobSucceeded");
        output.WriteLine($"[GPServer] GET /rest/services/{gpServiceId}/GPServer/{GpServerTaskName}/jobs/{gpJobId}?f=json -> esriJobSucceeded");
    }

    private static async Task<JsonElement> SendMcpRawAsync(HttpClient client, string method, object @params)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method,
            @params,
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Accept.ParseAdd("application/json");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        resp.IsSuccessStatusCode.Should().BeTrue($"MCP {method} failed ({resp.StatusCode}): {body}");
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static int ReserveFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static JobDefinition CreateHardenedGpuJobDefinition() => new()
    {
        JobDefinitionArn = JobDefArn,
        PlatformCapabilities = ["EC2"],
        ContainerProperties = new ContainerProperties
        {
            Image = WorkerImage,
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
            LinuxParameters = new LinuxParameters { SharedMemorySize = 8192 },
            Environment = [new Amazon.Batch.Model.KeyValuePair { Name = "AWS_EC2_METADATA_DISABLED", Value = "true" }],
        },
    };

    private static GpProcessReleaseLock BuildLahainaV2Lock(string weightsSha256, string weightsObjectKey) => new()
    {
        Process = new GpReleaseProcess
        {
            Name = ReleaseProcessName,
            Version = "0.1.0",
            Runtime = "python",
            Entrypoint = "packs.wildfire_burn_impact.tool:execute",
            Contract = new GpReleaseContract
            {
                InputSchemaSha256 = "sha256:" + new string('1', 64),
                OutputSchemaSha256 = "sha256:" + new string('2', 64),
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
            Sha256 = "sha256:" + new string('3', 64),
        },
        RuntimeImage = new GpReleaseRuntimeImage
        {
            Reference = WorkerImage,
            Digest = "sha256:7a39022ccdea2c2902e59e740aee4c6e4349de7082b7fd3fba417185e8b936ee",
        },
        WorkflowVersion = "1.0.0",
        ConfigurationReferences = [],
        Targets =
        [
            new GpReleaseTarget
            {
                Kind = "aws-batch",
                WorkerImageDigest = "sha256:7a39022ccdea2c2902e59e740aee4c6e4349de7082b7fd3fba417185e8b936ee",
                JobDefinitionName = "honua-geonemo-wildfire-v2",
            },
        ],
        Compatibility = new GpReleaseCompatibility
        {
            ServerContractVersion = new GpReleaseContractWindow { Minimum = 1, Maximum = 1 },
        },
        Artifacts =
        [
            new GpReleaseArtifact { Name = "burn_scars.parquet", Sha256 = "sha256:" + new string('4', 64), SizeBytes = 1024 },
        ],
        ValidationReceipts =
        [
            new GpReleaseValidationReceipt { Name = "gpu-smoke", Sha256 = "sha256:" + new string('5', 64), Status = "pass" },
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
                Sha256 = weightsSha256,
                ObjectKey = weightsObjectKey,
            },
            ProtocolMetadata = new GpReleaseProtocolMetadata
            {
                OgcProcessId = ProcessId,
                GpServerTaskName = GpServerTaskName,
                SkillName = "honua-wildfire-burn-impact",
                Title = "Wildfire Burn Impact (NVIDIA GeoNeMo Clay + dNBR)",
                Description = "Estimates wildfire burn severity and parcel impact from pre/post Sentinel-2 L2A STAC scenes.",
                Category = "GeoAI",
            },
        },
    };

    private static ICloudFileStorage CreateInMemoryCloudStorage(ConcurrentDictionary<string, byte[]> objects)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.AwsS3);
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var req = call.ArgAt<FileUploadRequest>(0);
                using var ms = new MemoryStream();
                await req.Content.CopyToAsync(ms);
                var bytes = ms.ToArray();
                objects[req.ObjectKeyOverride!] = bytes;
                return UploadResult.CreateSuccess(new CloudFile
                {
                    Provider = CloudStorageProvider.AwsS3,
                    FileId = req.ObjectKeyOverride!,
                    FileName = req.FileName,
                    StoragePath = req.ObjectKeyOverride!,
                    ContentType = req.ContentType,
                    SizeBytes = bytes.Length,
                    UploadedAt = DateTimeOffset.UtcNow,
                    ETag = "gen-1",
                });
            });
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<CloudFile?>(
                objects.TryGetValue(call.ArgAt<string>(0), out var bytes)
                    ? new CloudFile
                    {
                        Provider = CloudStorageProvider.AwsS3,
                        FileId = call.ArgAt<string>(0),
                        FileName = Path.GetFileName(call.ArgAt<string>(0)),
                        StoragePath = call.ArgAt<string>(0),
                        ContentType = "application/octet-stream",
                        SizeBytes = bytes.Length,
                        UploadedAt = DateTimeOffset.UtcNow,
                    }
                    : null));
        storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Stream?>(
                objects.TryGetValue(call.ArgAt<string>(0), out var bytes) ? new MemoryStream(bytes) : null));
        return storage;
    }

    /// <summary>
    /// Minimal loopback HTTP reverse proxy forwarding real TCP requests from the external Python
    /// harness subprocess into <see cref="WebAppFixture"/>'s in-process TestServer.
    /// </summary>
    private sealed class LoopbackTestServerProxy : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly HttpClient _target;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        private LoopbackTestServerProxy(HttpListener listener, HttpClient target)
        {
            _listener = listener;
            _target = target;
            _loop = Task.Run(RunAsync);
        }

        public static LoopbackTestServerProxy Start(int port, HttpClient target)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return new LoopbackTestServerProxy(listener, target);
        }

        private async Task RunAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => ForwardAsync(ctx), _cts.Token);
            }
        }

        private async Task ForwardAsync(HttpListenerContext ctx)
        {
            try
            {
                using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.HttpMethod), ctx.Request.RawUrl);
                if (ctx.Request.HasEntityBody
                    || ctx.Request.HttpMethod.Equals("PUT", StringComparison.OrdinalIgnoreCase)
                    || ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    var ms = new MemoryStream();
                    if (ctx.Request.HasEntityBody)
                    {
                        await ctx.Request.InputStream.CopyToAsync(ms, _cts.Token).ConfigureAwait(false);
                    }

                    var bodyBytes = ms.ToArray();
                    req.Content = new ByteArrayContent(bodyBytes);
                    req.Content.Headers.ContentLength = bodyBytes.Length;
                    if (!string.IsNullOrWhiteSpace(ctx.Request.ContentType))
                    {
                        req.Content.Headers.TryAddWithoutValidation("Content-Type", ctx.Request.ContentType);
                    }
                }

                foreach (string? key in ctx.Request.Headers.AllKeys)
                {
                    if (string.IsNullOrEmpty(key)
                        || key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var values = ctx.Request.Headers.GetValues(key);
                    if (values is not null)
                    {
                        req.Headers.TryAddWithoutValidation(key, values);
                    }
                }

                using var resp = await _target.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _cts.Token)
                    .ConfigureAwait(false);
                ctx.Response.StatusCode = (int)resp.StatusCode;
                if (resp.Content.Headers.ContentType is not null)
                {
                    ctx.Response.ContentType = resp.Content.Headers.ContentType.ToString();
                }

                foreach (var h in resp.Headers)
                {
                    if (!h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Response.Headers[h.Key] = string.Join(", ", h.Value);
                    }
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                await stream.CopyToAsync(ctx.Response.OutputStream, _cts.Token).ConfigureAwait(false);
                ctx.Response.OutputStream.Close();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    ctx.Response.StatusCode = 502;
                    ctx.Response.OutputStream.Close();
                }
                catch (ObjectDisposedException)
                {
                    // Listener already closing.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_listener.IsListening)
            {
                _listener.Stop();
            }
            _listener.Close();
            await _loop.ConfigureAwait(false);
            _cts.Dispose();
        }
    }
}
