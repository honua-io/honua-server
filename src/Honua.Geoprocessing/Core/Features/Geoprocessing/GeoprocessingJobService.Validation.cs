// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Infrastructure;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.ControlPlane;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed partial class GeoprocessingJobService
{
    public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
    {
        ValidatePlanStructure(plan);

        var violations = new List<GeoprocessingValidationFailure>();
        var warnings = new List<string>();
        var rasterValidationViolations = _artifacts.GetRasterSourceValidationFailures(plan);
        violations.AddRange(rasterValidationViolations);

        if (string.IsNullOrWhiteSpace(plan.PlanId))
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "EMPTY_PLAN_ID",
                Message = "Plan identifier is required.",
                FieldPath = "plan_id"
            });
        }

        if (plan.Steps.Count == 0)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "EMPTY_STEPS",
                Message = "Plan must contain at least one step.",
                FieldPath = "steps"
            });
        }

        var (catalogViolations, catalogWarnings) = ProcessPlanValidator.Validate(plan, _processCatalog, _analyticsLimits);
        violations.AddRange(catalogViolations);
        warnings.AddRange(catalogWarnings);

        // Surface the direct-submit execution reality (multi-step, sync-only/non-dispatchable
        // process ids, ignored non-Geoprocess step kinds) so the read-only pre-flight reports
        // the same limitations the submit path enforces rather than optimistically returning
        // isExecutable=true for a plan that would be rejected or silently under-execute.
        var (submitViolations, submitWarnings) = DirectSubmitPlanValidator.Evaluate(plan, _processCatalog);
        violations.AddRange(submitViolations);
        warnings.AddRange(submitWarnings);

        // A malformed descriptor or parameter binding gets its precise diagnostics instead
        // of the lower-value execution-boundary refusal that applies to otherwise valid
        // direct durable references.
        var rasterExecutionViolation = rasterValidationViolations.Count == 0
            ? GeoprocessingJobArtifactService.GetTypedRasterExecutionViolation(plan)
            : null;
        if (rasterExecutionViolation is not null)
        {
            violations.Add(rasterExecutionViolation);
        }

        foreach (var v in catalogViolations.Where(v => v.Code == "UNKNOWN_PROCESS"))
        {
            GeoprocessingServiceLog.UnknownProcessReferenced(_logger, v.FieldPath ?? "", v.Message);
        }

        var approvalGatedProcessId = ProcessDestructiveClassifier.FindFirstApprovalGatedProcessId(plan, _processCatalog);
        if (approvalGatedProcessId != null)
        {
            GeoprocessingServiceLog.DestructivePlanDetected(_logger, plan.PlanId ?? "", approvalGatedProcessId);
        }

        var approvalReq = _authorizer.EvaluateApproval(
            principal,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Process,
                Operation = OperatorOperation.Execute,
                IsDestructive = approvalGatedProcessId != null
            });

        var result = new PlanValidationResult
        {
            IsExecutable = violations.Count == 0,
            RequiresApproval = approvalReq.IsRequired,
            Violations = violations,
            Warnings = warnings
        };

        GeoprocessingServiceLog.PlanValidated(_logger, plan.PlanId ?? "", result.IsExecutable, violations.Count);

        return result;
    }

    public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
    {
        ValidatePlanStructure(plan);
        _artifacts.ValidateRasterSources(plan, CancellationToken.None);
        EnsurePlanCatalogValid(plan, _processCatalog);
        GeoprocessingJobArtifactService.EnsureTypedRasterExecutionSupported(plan);

        // Prefer the plan's declared outputs; when absent, derive the artifact kinds from
        // the catalog definitions of the plan's Geoprocess steps so the estimate reflects
        // what the processes actually produce instead of an empty list.
        var estimatedArtifacts = plan.Outputs.Count > 0
            ? plan.Outputs
            : DeriveArtifactKinds(plan);

        var sideEffects = DeriveSideEffects(plan);

        // Deterministic tiles & GPU-minute estimation for release-pinned GPU packs.
        if (TryResolveManagedPack(plan, out var activePack, out var packStep) && activePack is not null && packStep is not null)
        {
            var estimate = PackAdmissionValidator.ValidateAndEstimate(
                packStep.Inputs,
                protocolMetadata: null,
                activePack.Pack,
                _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions());

            sideEffects.Add(
                $"Estimated {estimate.EstimatedTiles} tiles across {estimate.AoiAreaKm2:F1} km² "
                + $"({estimate.EstimatedGpuMinutes:F2} GPU-minutes on {activePack.Pack.GpuResources.GpuCount} GPU; "
                + $"timeout ceiling {activePack.Pack.GpuResources.MaxTimeoutSeconds}s).");

            var packDryRun = new DryRunResult
            {
                EstimatedDurationSeconds = estimate.EstimatedDurationSeconds,
                DurationEstimateAvailable = true,
                EstimatedArtifacts = estimatedArtifacts,
                SideEffects = sideEffects,
                EstimatedTiles = estimate.EstimatedTiles,
                EstimatedGpuMinutes = estimate.EstimatedGpuMinutes,
                RequiresHeavyOperationConfirmation = estimate.RequiresMcpConfirmation,
                SelectedRuntime = activePack.Pack.RuntimeProfile,
                RoutingReason = "managed-gpu-pack",
            };

            GeoprocessingServiceLog.DryRunCompleted(_logger, plan.PlanId, packDryRun.EstimatedDurationSeconds);
            return packDryRun;
        }

        string selectedRuntime;
        string routingReason;
        if (RasterGpuRoutingPolicy.IsRasterOrSurfacePlan(plan))
        {
            var rasterRouting = RasterGpuRoutingPolicy.Evaluate(
                plan,
                _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions(),
                IsGpuRasterEntitled(),
                gpuSlotAvailable: true,
                protocolMetadata: null,
                isAdminOverride: principal.IsInRole("admin"));
            selectedRuntime = rasterRouting.SelectedRuntime;
            routingReason = rasterRouting.RoutingReason;
            if (string.Equals(selectedRuntime, RuntimeProfiles.GpuPack, StringComparison.Ordinal))
            {
                sideEffects.Add(
                    $"Selected GPU raster runtime '{selectedRuntime}' ({routingReason}); "
                    + "scale-to-zero Spot GPU startup may add cold-boot latency before CUDA execution.");
            }
        }
        else
        {
            selectedRuntime = RuntimeProfiles.Normalize(ResolveRequiredRuntimeProfile(plan, _processCatalog));
            routingReason = "catalog-default";
        }

        // No duration model exists yet, so do NOT fabricate estimatedDurationSeconds=0 as a
        // fact. Flag the estimate as unavailable and disclose it in plain language via
        // sideEffects so a caller does not read the placeholder 0 as an "instant" prediction.
        sideEffects.Add(
            "No duration estimate is available: the dry-run path does not model runtime cost, "
            + "so estimatedDurationSeconds is a placeholder (0), not a prediction (durationEstimateAvailable=false).");

        var result = new DryRunResult
        {
            EstimatedDurationSeconds = 0,
            DurationEstimateAvailable = false,
            EstimatedArtifacts = estimatedArtifacts,
            SideEffects = sideEffects,
            SelectedRuntime = selectedRuntime,
            RoutingReason = routingReason,
        };

        GeoprocessingServiceLog.DryRunCompleted(_logger, plan.PlanId, result.EstimatedDurationSeconds);

        return result;
    }

    private bool IsGpuRasterEntitled()
    {
        if (_licenseService is not null)
        {
            return _licenseService.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey).IsActive;
        }

        return _packCatalog?.IsEnabledAndEntitled() == true;
    }

    private static bool IsGpuConcurrencyDenial(GeoprocessingAdmissionException exception)
        => string.Equals(exception.PolicyRef, "concurrency:gpu:per-partition", StringComparison.Ordinal)
            || string.Equals(exception.PolicyRef, "backpressure:gpu:global", StringComparison.Ordinal);

    private bool TryResolveManagedPack(
        AnalysisPlan plan,
        out ActiveManagedPackRelease? activePack,
        out AnalysisPlanStep? step)
    {
        activePack = null;
        step = null;
        if (_packCatalog is null || plan.Steps.Count != 1)
        {
            return false;
        }

        var candidate = plan.Steps[0];
        if (candidate.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(candidate.ProcessId))
        {
            return false;
        }

        if (_packCatalog.TryGetActiveRelease(candidate.ProcessId, out activePack) && activePack is not null)
        {
            step = candidate;
            return true;
        }

        return false;
    }
}
