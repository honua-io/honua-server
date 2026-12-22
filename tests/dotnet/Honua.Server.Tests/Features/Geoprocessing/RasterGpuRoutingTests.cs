// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Protocol(TestProtocols.GPServer)]
[Operation(Operations.ProcessExecution)]
public sealed class RasterGpuRoutingTests
{
    private const string StubBase64 = "ZmFrZS1yYXN0ZXI=";

    [UnitTheory]
    [InlineData("surface.viewshed")]
    [InlineData("raster.interpolate-idw")]
    [InlineData("raster.interpolate-kriging")]
    [InlineData("surface.slope")]
    [InlineData("surface.aspect")]
    [InlineData("surface.hillshade")]
    [InlineData("surface.rugosity-tri")]
    [InlineData("surface.rugosity-tpi")]
    [InlineData("surface.roughness")]
    [InlineData("raster.map-algebra")]
    [InlineData("raster.spectral-index")]
    [InlineData("raster.reclassify")]
    [InlineData("raster.zonal-statistics")]
    public void Evaluate_DefaultFlagOff_PreservesNativeForAllEligibleRasterProcesses(string processId)
    {
        var plan = CreateRasterPlan(processId, width: 20_000, height: 20_000);
        var defaultOptions = new GpuPacksOptions();

        var (selectedRuntime, routingReason, usedFallback) = RasterGpuRoutingPolicy.Evaluate(
            plan,
            defaultOptions,
            isEntitled: true,
            gpuSlotAvailable: true);

        defaultOptions.Enabled.Should().BeFalse();
        defaultOptions.RasterGpuEnabled.Should().BeFalse();
        selectedRuntime.Should().Be(RuntimeProfiles.Native);
        routingReason.Should().Be(RasterGpuRoutingPolicy.ReasonRasterGpuDisabled);
        usedFallback.Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_Tier1Viewshed_AutoEscalatesAt12MPixels_AndStaysNativeAt1MPixels()
    {
        var options = CreateRasterGpuEnabledOptions();

        var largePlan = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000); // 12M px >= 10M
        var largeDecision = RasterGpuRoutingPolicy.Evaluate(largePlan, options, isEntitled: true, gpuSlotAvailable: true);
        largeDecision.SelectedRuntime.Should().Be(RuntimeProfiles.GpuPack);
        largeDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonAutoPixelEscalation);
        largeDecision.UsedGpuFallback.Should().BeFalse();

        var smallPlan = CreateRasterPlan("surface.viewshed", width: 1_000, height: 1_000); // 1M px < 10M
        var smallDecision = RasterGpuRoutingPolicy.Evaluate(smallPlan, options, isEntitled: true, gpuSlotAvailable: true);
        smallDecision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        smallDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonBelowPixelThreshold);
        smallDecision.UsedGpuFallback.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("surface.hillshade")]
    [InlineData("raster.zonal-statistics")]
    public void Evaluate_Tier2FocalAndZonal_AutoEscalatesAt120MPixels_AndStaysNativeAt20MPixels(string processId)
    {
        var options = CreateRasterGpuEnabledOptions();

        var largePlan = CreateRasterPlan(processId, width: 12_000, height: 10_000); // 120M px >= 100M
        var largeDecision = RasterGpuRoutingPolicy.Evaluate(largePlan, options, isEntitled: true, gpuSlotAvailable: true);
        largeDecision.SelectedRuntime.Should().Be(RuntimeProfiles.GpuPack);
        largeDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonAutoPixelEscalation);
        largeDecision.UsedGpuFallback.Should().BeFalse();

        var mediumPlan = CreateRasterPlan(processId, width: 5_000, height: 4_000); // 20M px < 100M
        var mediumDecision = RasterGpuRoutingPolicy.Evaluate(mediumPlan, options, isEntitled: true, gpuSlotAvailable: true);
        mediumDecision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        mediumDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonBelowPixelThreshold);
        mediumDecision.UsedGpuFallback.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("raster.clip")]
    [InlineData("surface.contour")]
    public void Evaluate_NonEligibleProcess_RefusesGpuComputeTier_AndKeepsAutoOnNative(string processId)
    {
        var options = CreateRasterGpuEnabledOptions();

        var gpuTierPlan = CreateRasterPlan(processId, width: 20_000, height: 20_000, computeTier: "gpu");
        Action act = () => RasterGpuRoutingPolicy.Evaluate(gpuTierPlan, options, isEntitled: true, gpuSlotAvailable: true);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*not eligible*");

        var autoPlan = CreateRasterPlan(processId, width: 20_000, height: 20_000, computeTier: "auto");
        var autoDecision = RasterGpuRoutingPolicy.Evaluate(autoPlan, options, isEntitled: true, gpuSlotAvailable: true);
        autoDecision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        autoDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonProcessNotGpuEligible);
        autoDecision.UsedGpuFallback.Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_UnentitledTenant_RefusesGpuTier_AndKeepsAutoOnNative()
    {
        var options = CreateRasterGpuEnabledOptions();

        var gpuPlan = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000, computeTier: "gpu");
        Action act = () => RasterGpuRoutingPolicy.Evaluate(gpuPlan, options, isEntitled: false, gpuSlotAvailable: true);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*not entitled*");

        var autoPlan = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000, computeTier: "auto");
        var autoDecision = RasterGpuRoutingPolicy.Evaluate(autoPlan, options, isEntitled: false, gpuSlotAvailable: true);
        autoDecision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        autoDecision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonGpuEntitlementMissing);
        autoDecision.UsedGpuFallback.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("ultra")]
    [InlineData("nvidia-a100")]
    [InlineData("gpu-8x")]
    public void Evaluate_InvalidComputeTier_ThrowsValidationException(string invalidTier)
    {
        var options = CreateRasterGpuEnabledOptions();
        var plan = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000, computeTier: invalidTier);

        Action act = () => RasterGpuRoutingPolicy.Evaluate(plan, options, isEntitled: true, gpuSlotAvailable: true);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*Invalid computeTier*");
    }

    [UnitTheory]
    [InlineData("resourceHints", "{\"gpu\":4}")]
    [InlineData("gpuCount", "4")]
    [InlineData("timeoutSeconds", "86400")]
    [InlineData("gp.resource.gpu_count", "8")]
    [InlineData("batch.vcpus", "64")]
    public void Evaluate_RawCallerComputeSizingOverride_ThrowsValidationException(string key, string value)
    {
        var options = CreateRasterGpuEnabledOptions();
        var plan = new AnalysisPlan
        {
            PlanId = "raw-sizing-plan",
            IntentId = "intent-raw-sizing",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.viewshed",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = StubBase64,
                        ["observerX"] = "0",
                        ["observerY"] = "0",
                        [key] = value,
                    },
                },
            ],
        };

        Action act = () => RasterGpuRoutingPolicy.Evaluate(plan, options, isEntitled: true, gpuSlotAvailable: true);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*computeTier*");
    }

    [UnitTheory]
    [InlineData("auto")]
    [InlineData("gpu")]
    public void Evaluate_WhenGpuBusyAndFallbackEnabled_FallsBackToNativeWithConcurrencyReason(string computeTier)
    {
        var options = CreateRasterGpuEnabledOptions(fallbackToNativeWhenGpuBusy: true);
        var plan = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000, computeTier: computeTier);

        var decision = RasterGpuRoutingPolicy.Evaluate(plan, options, isEntitled: true, gpuSlotAvailable: false);

        decision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        decision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonGpuConcurrencyFallbackNative);
        decision.UsedGpuFallback.Should().BeTrue();
    }

    [UnitTest]
    public void Evaluate_ExplicitCpuTier_StaysOnNativeEvenForLargeRaster()
    {
        var options = CreateRasterGpuEnabledOptions();
        var plan = CreateRasterPlan("surface.viewshed", width: 10_000, height: 10_000, computeTier: "cpu");

        var decision = RasterGpuRoutingPolicy.Evaluate(plan, options, isEntitled: true, gpuSlotAvailable: true);

        decision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        decision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonCallerCpuTier);
        decision.UsedGpuFallback.Should().BeFalse();
    }

    [UnitTest]
    public void BuiltInProcessCatalog_ExposesBoundedComputeTierOnlyOnEligibleRasterProcesses()
    {
        var catalog = new BuiltInProcessCatalog();

        foreach (var processId in RasterGpuRoutingPolicy.GpuEligibleRasterProcesses)
        {
            var definition = catalog.GetProcess(processId);
            definition.Should().NotBeNull($"eligible process '{processId}' must exist in catalog");
            var computeTierParam = definition!.Parameters.SingleOrDefault(p => p.Name == "computeTier");
            computeTierParam.Should().NotBeNull($"eligible process '{processId}' must expose computeTier");
            computeTierParam!.Required.Should().BeFalse();
            computeTierParam.DefaultValue.Should().Be("auto");
            computeTierParam.AllowedValues.Should().BeEquivalentTo(["auto", "cpu", "gpu"]);
        }

        foreach (var nonEligible in new[] { "raster.clip", "surface.contour", "raster.reproject", "geometry.buffer" })
        {
            var definition = catalog.GetProcess(nonEligible);
            definition.Should().NotBeNull();
            definition!.Parameters.Should().NotContain(p => p.Name == "computeTier");
        }
    }

    [UnitTest]
    public void DryRunPlan_PopulatesSelectedRuntimeAndRoutingReason()
    {
        var gpuOptions = CreateRasterGpuEnabledOptions();
        var service = CreateJobService(gpuOptions, isEntitled: true, out _);

        var gpuViewshedPlan = new AnalysisPlan
        {
            PlanId = "dry-run-viewshed-gpu",
            IntentId = "intent-viewshed-gpu",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.viewshed",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = StubBase64,
                        ["observerX"] = "10",
                        ["observerY"] = "20",
                        ["computeTier"] = "gpu",
                    },
                },
            ],
        };

        var gpuDryRun = service.DryRunPlan(gpuViewshedPlan, CreatePrincipal(isAdmin: true));
        gpuDryRun.SelectedRuntime.Should().Be(RuntimeProfiles.GpuPack);
        gpuDryRun.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonCallerGpuTier);

        var smallViewshedPlan = new AnalysisPlan
        {
            PlanId = "dry-run-viewshed-cpu",
            IntentId = "intent-viewshed-cpu",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.viewshed",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = StubBase64,
                        ["observerX"] = "10",
                        ["observerY"] = "20",
                    },
                },
            ],
        };

        var cpuDryRun = service.DryRunPlan(smallViewshedPlan, CreatePrincipal());
        cpuDryRun.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        cpuDryRun.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonBelowPixelThreshold);
    }

    [UnitTest]
    public async Task DryRunPlanTool_SurfacesSelectedRuntimeAndRoutingReasonInMcpJson()
    {
        var gpuOptions = CreateRasterGpuEnabledOptions();
        var jobService = CreateJobService(gpuOptions, isEntitled: true, out _);
        var tool = new DryRunPlanTool(jobService, NullLogger<DryRunPlanTool>.Instance);

        var httpContext = new DefaultHttpContext { User = CreatePrincipal(isAdmin: true) };
        var args = JsonElement.Parse(
            """
            {
              "plan": {
                "planId": "mcp-dry-run-viewshed",
                "intentId": "intent-mcp-viewshed",
                "steps": [
                  {
                    "stepId": "s1",
                    "kind": "geoprocess",
                    "processId": "surface.viewshed",
                    "inputs": {
                      "source": "ZmFrZS1yYXN0ZXI=",
                      "observerX": "10",
                      "observerY": "20",
                      "computeTier": "gpu"
                    }
                  }
                ]
              }
            }
            """);

        var response = await tool.InvokeAsync(httpContext, args, CancellationToken.None);

        response.IsError.Should().BeFalse();
        var structured = response.StructuredContent!.Value;
        structured.GetProperty("selectedRuntime").GetString().Should().Be(RuntimeProfiles.GpuPack);
        structured.GetProperty("routingReason").GetString().Should().Be(RasterGpuRoutingPolicy.ReasonCallerGpuTier);
    }

    [UnitTest]
    public async Task SubmitJobAsync_StampsRoutingMetadata_AndFallsBackToNativeWhenGpuSlotBusy()
    {
        // 1. Default flag-off keeps existing native CPU behavior and stamps routing metadata.
        var defaultService = CreateJobService(new GpuPacksOptions(), isEntitled: true, out var defaultStore);
        var viewshedPlan = new AnalysisPlan
        {
            PlanId = "submit-viewshed-default",
            IntentId = "intent-submit-default",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.viewshed",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = StubBase64,
                        ["observerX"] = "10",
                        ["observerY"] = "20",
                    },
                },
            ],
        };

        var defaultJob = await defaultService.SubmitJobAsync(viewshedPlan, idempotencyKey: null, CreatePrincipal());
        defaultJob.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
        defaultJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey].Should().Be(RuntimeProfiles.Native);
        defaultJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingReasonParameterKey]
            .Should().Be(RasterGpuRoutingPolicy.ReasonRasterGpuDisabled);
        await defaultStore.Received(1).TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());

        // 2. When GPU is enabled, entitled, escalated, AND tenant GPU concurrency slot is full,
        //    SubmitJobAsync falls back cleanly to Native CPU with gpu-concurrency-fallback-native.
        var activeGpuJob = new ExecutionJobRecord
        {
            OperationId = "existing-gpu-job-1",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "gpu-busy-holder",
                RuntimeProfile = RuntimeProfiles.GpuPack,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionAdmissionEvaluator.PartitionKeyParameterKey] = "tenant-a",
                    ["batch.gpu_count"] = "1",
                },
            },
        };

        var busyStore = Substitute.For<IExecutionJobStore>();
        busyStore.ListActiveAsync(null, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ExecutionJobRecord>>([activeGpuJob]));
        busyStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var admissionOpts = Substitute.For<IOptionsMonitor<ExecutionAdmissionOptions>>();
        admissionOpts.CurrentValue.Returns(new ExecutionAdmissionOptions
        {
            Enabled = true,
            MaxConcurrentJobsPerPartition = 10,
            MaxConcurrentJobsGlobal = 50,
            MaxConcurrentGpuJobsPerPartition = 1,
            MaxConcurrentGpuJobsGlobal = 4,
            MaxCostWeightPerPartition = 1000,
        });

        var admissionEvaluator = new ExecutionAdmissionEvaluator(
            admissionOpts,
            TimeProvider.System,
            NullLogger<ExecutionAdmissionEvaluator>.Instance,
            busyStore);

        var gpuFallbackService = CreateJobService(
            CreateRasterGpuEnabledOptions(fallbackToNativeWhenGpuBusy: true),
            isEntitled: true,
            out _,
            jobStoreOverride: busyStore,
            admissionEvaluator: admissionEvaluator);

        var gpuViewshedPlan = new AnalysisPlan
        {
            PlanId = "submit-viewshed-fallback",
            IntentId = "intent-viewshed-fallback",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.viewshed",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["source"] = StubBase64,
                        ["observerX"] = "10",
                        ["observerY"] = "20",
                        ["computeTier"] = "gpu",
                    },
                },
            ],
        };

        var fallbackJob = await gpuFallbackService.SubmitJobAsync(gpuViewshedPlan, idempotencyKey: null, CreatePrincipal("tenant-a", isAdmin: true));
        fallbackJob.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
        fallbackJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey].Should().Be(RuntimeProfiles.Native);
        fallbackJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingReasonParameterKey]
            .Should().Be(RasterGpuRoutingPolicy.ReasonGpuConcurrencyFallbackNative);
        fallbackJob.Audit.CustomCodeOwnerScope.Should().BeNull();
        fallbackJob.Spec.Parameters.Should().NotContainKey("env.CUSTOMCODE_ENTRYPOINT");
    }

    [UnitTest]
    public void Evaluate_ColdSpotDefaults_KeepSmallRastersOnNativeAndEscalateAtEmpiricalBreakEven()
    {
        var coldSpotOptions = new GpuPacksOptions
        {
            Enabled = true,
            RasterGpuEnabled = true,
            RasterGpuAutoRouting = true,
            RasterGpuWarmPoolAvailable = false, // default for scale-to-zero Spot
        };

        // Viewshed: 12 MP stays native on cold Spot (< 300 MP), 350 MP escalates
        var viewshed12Mp = CreateRasterPlan("surface.viewshed", width: 4_000, height: 3_000);
        RasterGpuRoutingPolicy.Evaluate(viewshed12Mp, coldSpotOptions, true, true)
            .Should().Be((RuntimeProfiles.Native, RasterGpuRoutingPolicy.ReasonBelowPixelThreshold, false));

        var viewshed350Mp = CreateRasterPlan("surface.viewshed", width: 20_000, height: 17_500);
        RasterGpuRoutingPolicy.Evaluate(viewshed350Mp, coldSpotOptions, true, true)
            .Should().Be((RuntimeProfiles.GpuPack, RasterGpuRoutingPolicy.ReasonAutoPixelEscalation, false));

        // Hillshade: 120 MP stays native on cold Spot (< 4 GP), 4.5 GP escalates
        var hillshade120Mp = CreateRasterPlan("surface.hillshade", width: 12_000, height: 10_000);
        RasterGpuRoutingPolicy.Evaluate(hillshade120Mp, coldSpotOptions, true, true)
            .Should().Be((RuntimeProfiles.Native, RasterGpuRoutingPolicy.ReasonBelowPixelThreshold, false));

        var hillshade4_5Gp = CreateRasterPlan("surface.hillshade", width: 75_000, height: 60_000);
        RasterGpuRoutingPolicy.Evaluate(hillshade4_5Gp, coldSpotOptions, true, true)
            .Should().Be((RuntimeProfiles.GpuPack, RasterGpuRoutingPolicy.ReasonAutoPixelEscalation, false));
    }

    [UnitTheory]
    [InlineData("surface.slope")]
    [InlineData("raster.interpolate-idw")]
    [InlineData("raster.map-algebra")]
    public void Evaluate_UnimplementedGpuRasterProcess_NeverRoutesToGpu(string processId)
    {
        var options = CreateRasterGpuEnabledOptions();
        var autoPlan = CreateRasterPlan(processId, width: 20_000, height: 20_000, computeTier: "auto");
        RasterGpuRoutingPolicy.Evaluate(autoPlan, options, true, true)
            .Should().Be((RuntimeProfiles.Native, RasterGpuRoutingPolicy.ReasonGpuKernelNotImplemented, false));

        var gpuPlan = CreateRasterPlan(processId, width: 20_000, height: 20_000, computeTier: "gpu");
        Action act = () => RasterGpuRoutingPolicy.Evaluate(gpuPlan, options, true, true);
        act.Should().Throw<GeoprocessingValidationException>().WithMessage("*implemented GPU raster kernel*");
    }

    [UnitTest]
    public void Evaluate_FinOpsGuards_BlockTinyRasterGpuTierAndUntrustedPixelHints()
    {
        var options = CreateRasterGpuEnabledOptions();

        // 1x1 raster cannot boot GPU for non-admin callers
        var tinyPlan = CreateRasterPlan("surface.hillshade", width: 1, height: 1, computeTier: "gpu");
        Action nonAdminAct = () => RasterGpuRoutingPolicy.Evaluate(tinyPlan, options, true, true, protocolMetadata: null, isAdminOverride: false);
        nonAdminAct.Should().Throw<GeoprocessingValidationException>().WithMessage("*server-verified raster dimensions*");

        // Admin override is permitted
        RasterGpuRoutingPolicy.Evaluate(tinyPlan, options, true, true, protocolMetadata: null, isAdminOverride: true)
            .Should().Be((RuntimeProfiles.GpuPack, RasterGpuRoutingPolicy.ReasonCallerGpuTier, false));

        // Caller-spoofed estimatedPixels / pixelCount / width+height strings are ignored
        var spoofedStep = new AnalysisPlanStep
        {
            StepId = "s1",
            Kind = AnalysisPlanStepKind.Geoprocess,
            ProcessId = "surface.viewshed",
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["source"] = StubBase64,
                ["estimatedPixels"] = "999999999999",
                ["pixelCount"] = "999999999999",
                ["width"] = "50000",
                ["height"] = "50000",
            },
        };
        RasterGpuRoutingPolicy.EstimatePixelCount(spoofedStep).Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitJobAsync_BuiltInRasterGpuEscalation_BridgesToBakedGpuRasterOpsWithOwnerScopeAndClampedTimeout()
    {
        var options = CreateRasterGpuEnabledOptions();
        options.RasterGpuMaxTimeoutSeconds = 900;
        options.AllowedStacHosts = ["earth-search.aws.element84.com"];

        var jobService = CreateJobService(
            options,
            isEntitled: true,
            out _,
            withGpuBridge: true);

        var job = await jobService.SubmitJobAsync(
            CreateGpuTierViewshedPlan(), idempotencyKey: null, CreatePrincipal("tenant-a", isAdmin: true));

        job.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.GpuPack);
        job.Audit.CustomCodeOwnerScope.Should().NotBeNull();
        job.Audit.CustomCodeOwnerScope!.TenantId.Should().Be("tenant-a");
        job.Spec.Parameters["env.CUSTOMCODE_SOURCE_MODE"].Should().Be("baked");
        job.Spec.Parameters["env.CUSTOMCODE_ENTRYPOINT"].Should().Be("packs.gpu_raster_ops.tool:execute");
        job.Spec.Parameters["env.HONUA_BASE_URL"].Should().Be("https://api.honua.test");
        job.Spec.Parameters["batch.timeout_seconds"].Should().Be("900");

        using var paramsDoc = JsonDocument.Parse(job.Spec.Parameters["env.CUSTOMCODE_PARAMS_JSON"]);
        paramsDoc.RootElement.GetProperty("operation").GetString().Should().Be("surface.viewshed");
        paramsDoc.RootElement.GetProperty("device").GetString().Should().Be("cuda");
        paramsDoc.RootElement.GetProperty("observerX").GetString().Should().Be("10");
    }

    [UnitTest]
    public async Task SubmitJobAsync_BuiltInRasterGpuEscalation_LeavesTheReconcilerDefaultAttemptLimit()
    {
        var options = CreateRasterGpuEnabledOptions();
        options.AllowedStacHosts = ["earth-search.aws.element84.com"];
        var jobService = CreateJobService(options, isEntitled: true, out _, withGpuBridge: true);

        var job = await jobService.SubmitJobAsync(
            CreateGpuTierViewshedPlan(), idempotencyKey: null, CreatePrincipal("tenant-a", isAdmin: true));

        job.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.GpuPack);
        job.Audit.CustomCodeOwnerScope.Should().NotBeNull();
        job.Spec.Parameters.Should().NotContainKey(GpResourceProfile.BatchRetryAttemptsKey);
        job.RetryPolicy.Should().BeNull();
    }

    [UnitTest]
    public async Task EnsurePlanExecutionTierAuthorized_GpuTierBeforeRasterSizesAreResolved_IsNotRefused()
    {
        var jobService = CreateJobService(CreateRasterGpuEnabledOptions(), isEntitled: true, out _);

        var act = () => jobService.EnsurePlanExecutionTierAuthorizedAsync(CreateGpuTierViewshedPlan(), CreatePrincipal());

        await act.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task SubmitJobAsync_RasterTooSmallForTheGpuWithoutANativeWorker_IsRefused()
    {
        var jobService = CreateJobService(CreateRasterGpuEnabledOptions(), isEntitled: true, out var store, withGpuBridge: false);

        var act = () => jobService.SubmitJobAsync(
            CreateRasterPlan(
                "surface.viewshed", width: 10, height: 10,
                extraInputs: new Dictionary<string, string> { ["observerX"] = "10", ["observerY"] = "20" }),
            idempotencyKey: null,
            CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>().WithMessage("*'surface.viewshed'*native GDAL worker*");
        await store.DidNotReceiveWithAnyArgs().TryCreateAsync(default!, default, default);
    }

    private static AnalysisPlan CreateGpuTierViewshedPlan() => new()
    {
        PlanId = "submit-viewshed-gpu-bridge",
        IntentId = "intent-viewshed-gpu-bridge",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "s1",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "surface.viewshed",
                Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["source"] = StubBase64,
                    ["observerX"] = "10",
                    ["observerY"] = "20",
                    ["computeTier"] = "gpu",
                },
            },
        ],
    };

    private static GpuPacksOptions CreateRasterGpuEnabledOptions(bool fallbackToNativeWhenGpuBusy = true) => new()
    {
        Enabled = true,
        RasterGpuEnabled = true,
        RasterGpuAutoRouting = true,
        RasterGpuWarmPoolAvailable = true,
        RasterGpuComputeHeavyMinPixels = 10_000_000,
        RasterGpuDefaultMinPixels = 100_000_000,
        FallbackToNativeWhenGpuBusy = fallbackToNativeWhenGpuBusy,
    };

    private static AnalysisPlan CreateRasterPlan(
        string processId,
        long width,
        long height,
        int bands = 1,
        string? computeTier = null,
        IReadOnlyDictionary<string, string>? extraInputs = null)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (extraInputs is not null)
        {
            foreach (var (k, v) in extraInputs)
            {
                inputs[k] = v;
            }
        }
        if (!string.IsNullOrWhiteSpace(computeTier))
        {
            inputs[RasterGpuRoutingPolicy.ComputeTierParameterName] = computeTier;
        }

        var descriptor = new ObjectStoreCogRasterSourceDescriptor
        {
            Version = "v1",
            Provider = CloudStorageProvider.AwsS3,
            StoreReference = "test-bucket",
            ObjectKey = "rasters/dem.tif",
            DeclaredDimensions = new RasterSourceDimensions(width, height, bands, BitsPerSample: 32),
            Content = new RasterContentIdentity
            {
                SizeBytes = width * height * bands * 4,
                MediaType = "image/tiff",
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant-a",
                AuthorizationSnapshotReference = "snap-1",
            },
        };

        return new AnalysisPlan
        {
            PlanId = $"plan-{processId}",
            IntentId = $"intent-{processId}",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = processId,
                    Inputs = inputs,
                    RasterSources = new Dictionary<string, RasterSourceDescriptor>(StringComparer.Ordinal)
                    {
                        ["source"] = descriptor,
                    },
                },
            ],
        };
    }

    private static GeoprocessingJobService CreateJobService(
        GpuPacksOptions gpuPacksOptions,
        bool isEntitled,
        out IExecutionJobStore jobStore,
        IExecutionJobStore? jobStoreOverride = null,
        IExecutionAdmissionEvaluator? admissionEvaluator = null,
        bool withGpuBridge = true)
    {
        var progressStore = Substitute.For<IUniversalProgressStore>();
        var cancellationNotifier = Substitute.For<IJobCancellationNotifier>();
        var authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        jobStore = jobStoreOverride ?? Substitute.For<IExecutionJobStore>();
        if (jobStoreOverride is null)
        {
            jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(true));
        }

        authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Allowed()));
        approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        var executorOptions = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        executorOptions.CurrentValue.Returns(new GeoprocessingExecutorOptions());

        var gpuOptionsMonitor = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOptionsMonitor.CurrentValue.Returns(gpuPacksOptions);

        var licenseService = Substitute.For<ILicenseEntitlementService>();
        licenseService.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey)
            .Returns(new LicenseEntitlementDecision(
                FeatureCatalog.GpuGeoprocessingKey,
                IsActive: isEntitled,
                Edition: isEntitled ? HonuaEdition.Enterprise : HonuaEdition.Community,
                ValidationState: LicenseValidationState.Valid,
                RequiredEdition: HonuaEdition.Enterprise,
                UpgradeMessage: string.Empty));

        IExecutionJobDefinitionRegistry? workloadRegistry = null;
        IScopedJobTokenIssuer? tokenIssuer = null;
        ICloudFileStorage? artifactStorage = null;
        IOptionsMonitor<Honua.Geoprocessing.CustomCode.CustomCodeOptions>? customCodeOptions = null;
        IReadOnlyList<IBatchComputeBackend>? backends = null;

        if (withGpuBridge)
        {
            const string gpuImage = "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
            workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ExecutionJobDefinition>>(
            [
                new ExecutionJobDefinition
                {
                    WorkloadId = "gpu-raster-workload",
                    WorkloadName = "GPU Raster Workload",
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.AwsBatch,
                    Backend = "aws-batch",
                    RuntimeProfile = RuntimeProfiles.GpuPack,
                    ArtifactReference = gpuImage,
                    Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["batch.job_queue_arn"] = "arn:aws:batch:us-west-2:123456789012:job-queue/gpu-queue",
                        ["batch.job_definition_arn"] = "arn:aws:batch:us-west-2:123456789012:job-definition/gpu-def:1",
                    },
                },
                new ExecutionJobDefinition
                {
                    WorkloadId = "native-raster-workload",
                    WorkloadName = "Native Raster Workload",
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.LocalProcess,
                    Backend = LocalBatchComputeBackend.BackendId,
                    RuntimeProfile = RuntimeProfiles.Native,
                    ArtifactReference = "local",
                },
            ]));

            var mockGpuBackend = Substitute.For<IBatchComputeBackend>();
            mockGpuBackend.BackendName.Returns("aws-batch");
            mockGpuBackend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
            mockGpuBackend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new BatchComputeSubmissionResult
                {
                    Status = ExecutionJobStatus.Queued,
                    ProviderOperationId = "aws-batch-raster-1",
                    Message = "Submitted",
                }));
            backends = [mockGpuBackend];

            tokenIssuer = Substitute.For<IScopedJobTokenIssuer>();
            artifactStorage = Substitute.For<ICloudFileStorage>();
            artifactStorage.Provider.Returns(CloudStorageProvider.AwsS3);
            customCodeOptions = Substitute.For<IOptionsMonitor<Honua.Geoprocessing.CustomCode.CustomCodeOptions>>();
            customCodeOptions.CurrentValue.Returns(new Honua.Geoprocessing.CustomCode.CustomCodeOptions
            {
                ApiBaseUrl = "https://api.honua.test",
            });
        }

        return new GeoprocessingJobService(
            progressStore,
            [cancellationNotifier],
            authEvaluator,
            approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            executorOptions,
            jobStore: jobStore,
            workloadRegistry: workloadRegistry,
            backends: backends,
            admissionEvaluator: admissionEvaluator,
            scopedJobTokenIssuer: tokenIssuer,
            customCodeOptions: customCodeOptions,
            customCodeArtifactStorage: artifactStorage,
            gpuPacksOptions: gpuOptionsMonitor,
            licenseService: licenseService);
    }

    private static ClaimsPrincipal CreatePrincipal(string tenantId = "tenant-a", bool isAdmin = false)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
            new(ClaimTypes.Name, "user-1"),
            new("tenant_id", tenantId),
        };
        if (isAdmin)
        {
            claims.Add(new(ClaimTypes.Role, "admin"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }
}
