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
    private const string StubPointsBase64 = "eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24iLCJmZWF0dXJlcyI6W119";

    [Theory]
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

    [Fact]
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

    [Theory]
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

    [Theory]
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

    [Fact]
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

    [Theory]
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

    [Theory]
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

    [Theory]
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

    [Fact]
    public void Evaluate_ExplicitCpuTier_StaysOnNativeEvenForLargeRaster()
    {
        var options = CreateRasterGpuEnabledOptions();
        var plan = CreateRasterPlan("surface.viewshed", width: 10_000, height: 10_000, computeTier: "cpu");

        var decision = RasterGpuRoutingPolicy.Evaluate(plan, options, isEntitled: true, gpuSlotAvailable: true);

        decision.SelectedRuntime.Should().Be(RuntimeProfiles.Native);
        decision.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonCallerCpuTier);
        decision.UsedGpuFallback.Should().BeFalse();
    }

    [Fact]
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

    [Fact]
    public void DryRunPlan_PopulatesSelectedRuntimeAndRoutingReason()
    {
        var gpuOptions = CreateRasterGpuEnabledOptions();
        var service = CreateJobService(gpuOptions, isEntitled: true, out _);

        var largeIdwPlan = new AnalysisPlan
        {
            PlanId = "dry-run-idw-gpu",
            IntentId = "intent-idw-gpu",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "raster.interpolate-idw",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["points"] = StubPointsBase64,
                        ["width"] = "4000",
                        ["height"] = "3000",
                    },
                },
            ],
        };

        var gpuDryRun = service.DryRunPlan(largeIdwPlan, CreatePrincipal());
        gpuDryRun.SelectedRuntime.Should().Be(RuntimeProfiles.GpuPack);
        gpuDryRun.RoutingReason.Should().Be(RasterGpuRoutingPolicy.ReasonAutoPixelEscalation);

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

    [Fact]
    public async Task DryRunPlanTool_SurfacesSelectedRuntimeAndRoutingReasonInMcpJson()
    {
        var gpuOptions = CreateRasterGpuEnabledOptions();
        var jobService = CreateJobService(gpuOptions, isEntitled: true, out _);
        var tool = new DryRunPlanTool(jobService, NullLogger<DryRunPlanTool>.Instance);

        var httpContext = new DefaultHttpContext { User = CreatePrincipal() };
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

    [Fact]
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

        var gpuIdwPlan = new AnalysisPlan
        {
            PlanId = "submit-idw-fallback",
            IntentId = "intent-idw-fallback",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "raster.interpolate-idw",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["points"] = StubPointsBase64,
                        ["width"] = "4000",
                        ["height"] = "3000",
                    },
                },
            ],
        };

        var fallbackJob = await gpuFallbackService.SubmitJobAsync(gpuIdwPlan, idempotencyKey: null, CreatePrincipal("tenant-a"));
        fallbackJob.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
        fallbackJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey].Should().Be(RuntimeProfiles.Native);
        fallbackJob.Spec.Parameters[RasterGpuRoutingPolicy.RoutingReasonParameterKey]
            .Should().Be(RasterGpuRoutingPolicy.ReasonGpuConcurrencyFallbackNative);
    }

    private static GpuPacksOptions CreateRasterGpuEnabledOptions(bool fallbackToNativeWhenGpuBusy = true) => new()
    {
        Enabled = true,
        RasterGpuEnabled = true,
        RasterGpuAutoRouting = true,
        RasterGpuComputeHeavyMinPixels = 10_000_000,
        RasterGpuDefaultMinPixels = 100_000_000,
        FallbackToNativeWhenGpuBusy = fallbackToNativeWhenGpuBusy,
    };

    private static AnalysisPlan CreateRasterPlan(
        string processId,
        long width,
        long height,
        int bands = 1,
        string? computeTier = null)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(computeTier))
        {
            inputs[RasterGpuRoutingPolicy.ComputeTierParameterName] = computeTier;
        }

        var descriptor = new ObjectStoreCogRasterSourceDescriptor
        {
            Version = "v1",
            Provider = CloudStorageProvider.AwsS3,
            StoreReference = "s3://test-bucket",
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
        IExecutionAdmissionEvaluator? admissionEvaluator = null)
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

        return new GeoprocessingJobService(
            progressStore,
            [cancellationNotifier],
            authEvaluator,
            approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            executorOptions,
            jobStore: jobStore,
            admissionEvaluator: admissionEvaluator,
            gpuPacksOptions: gpuOptionsMonitor,
            licenseService: licenseService);
    }

    private static ClaimsPrincipal CreatePrincipal(string tenantId = "tenant-a")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
            new(ClaimTypes.Name, "user-1"),
            new("tenant_id", tenantId),
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }
}
