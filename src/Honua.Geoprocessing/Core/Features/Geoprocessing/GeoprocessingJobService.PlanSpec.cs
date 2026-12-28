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
    private static OperationPriority ResolvePriority(Dictionary<string, string> specParams)
    {
        if (specParams.TryGetValue("admission.priority", out var raw)
            && DefinedEnumParser.ParseOrNull<OperationPriority>(raw) is { } parsed)
        {
            return parsed;
        }

        return OperationPriority.Normal;
    }

    private static string? ResolveRequiredRuntimeProfile(AnalysisPlan plan, IProcessCatalog processCatalog)
        => ResolveRuntimeRequirement(plan, processCatalog)?.RuntimeProfile;

    private static RuntimeRequirement? ResolveRuntimeRequirement(
        AnalysisPlan plan,
        IProcessCatalog processCatalog)
    {
        foreach (var step in plan.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.ProcessId))
            {
                continue;
            }

            var definition = processCatalog.GetProcess(step.ProcessId);
            if (definition == null)
            {
                continue;
            }

            var profile = RuntimeProfiles.Normalize(definition.RuntimeProfile);
            if (!string.Equals(profile, RuntimeProfiles.Managed, StringComparison.Ordinal))
            {
                return new RuntimeRequirement(step.ProcessId, profile);
            }

            // Dynamic escalation: a few catalog processes are managed for their
            // in-memory fast paths but require the native PROJ-backed worker for
            // datum-shift inputs. The catalog RuntimeProfile is a STATIC per-process
            // declaration that cannot express "managed for some inputs, native for
            // others", so inspect the step inputs here. transform.reproject escalates
            // to native when the from/to SRID pair is not a managed fast path (i.e. a
            // datum/grid shift): the GDAL worker's GdalVectorReprojectJobExecutor
            // handles the SAME transform.reproject process id under the native profile.
            if (RequiresNativeRuntimeEscalation(step))
            {
                return new RuntimeRequirement(step.ProcessId, RuntimeProfiles.Native);
            }
        }

        return null;
    }

    // Missing or unparseable SRIDs stay on the managed executor so it returns the input-validation error instead of routing to the native worker.
    private static bool RequiresNativeRuntimeEscalation(AnalysisPlanStep step)
    {
        if (!string.Equals(step.ProcessId, ReprojectTransformExecutor.HandledProcessId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!step.Inputs.TryGetValue("fromSrid", out var fromRaw)
            || !step.Inputs.TryGetValue("toSrid", out var toRaw))
        {
            return false;
        }

        if (!ManagedReprojectFastPath.TryParseSrid(fromRaw, out var fromSrid)
            || !ManagedReprojectFastPath.TryParseSrid(toRaw, out var toSrid))
        {
            return false;
        }

        return ManagedReprojectFastPath.RequiresNativeWorker(fromSrid, toSrid);
    }

    private static GpResourceProfile ResolveCatalogResources(AnalysisPlan plan, IProcessCatalog processCatalog)
    {
        var derived = GpResourceProfile.Empty;
        foreach (var step in plan.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.ProcessId))
            {
                continue;
            }

            var definition = processCatalog.GetProcess(step.ProcessId);
            if (definition == null)
            {
                continue;
            }

            derived = derived.MergeMax(GpResourceProfile.ForProcess(definition));
        }

        return derived;
    }

    private static ExecutionJobSpec BuildSpec(
        AnalysisPlan plan,
        Dictionary<string, string> specParams,
        HashSet<string> requestMetadataKeys,
        ExecutionJobDefinition? workload,
        string? requiredRuntimeProfile,
        GpResourceProfile resourceProfile)
    {
        var releasePinned = specParams.ContainsKey(GpProcessReleaseAdmission.ReleaseLockDigestParam);
        if (workload == null)
        {
            // The no-registered-workload case (the default) is built through the shared
            // spec builder so the durable spec — parameter bag AND envelope — is
            // identical to the one the GP Devkit local runner produces for the same
            // plan. The per-job resource profile is NOT projected here: the
            // batch.* sizing keys are meaningless to the local/Kubernetes baseline and would
            // break the local-runner spec-parity invariant.
            return GeoprocessingSpecBuilder.BuildNoWorkloadSpec(plan, specParams, requiredRuntimeProfile);
        }

        // Project the plan's id / process-definitions / output kinds / step inputs onto
        // the workload-supplied parameter bag through the same shared projection.
        GeoprocessingSpecBuilder.ProjectPlanParameters(plan, specParams);

        // Project the per-job resource profile onto the batch.* params BEFORE merging the workload
        // defaults: the profile already folds in any explicit gp.resource.* request values, and
        // set-if-absent semantics below make it win over the workload's baseline sizing.
        resourceProfile.ProjectOnto(specParams);

        foreach (var kv in workload.Parameters)
        {
            // A release owns its code and provider revision. In particular, adding the
            // workload's tier pool here would make AWS Batch ignore the pinned single ARN.
            if (GpProcessReleaseAdmission.IsPinnedParameter(kv.Key, specParams))
            {
                continue;
            }

            if (requestMetadataKeys.Contains(kv.Key))
            {
                // The workload definition is authoritative for the parameters it declares: a
                // request metadata entry of the same name never replaces the operator's value.
                specParams[kv.Key] = kv.Value;
            }
            else
            {
                // Server-stamped entries (plan projection, per-job sizing, admission, custom-code
                // injection) keep their precedence over the workload's baseline.
                specParams.TryAdd(kv.Key, kv.Value);
            }

            if (releasePinned && IsProtocolControl(kv.Key))
            {
                specParams[ReleaseControlDefaultPrefix + kv.Key] = specParams[kv.Key];
            }
        }

        return new ExecutionJobSpec
        {
            Kind = workload.Kind,
            TargetKind = workload.TargetKind,
            Backend = workload.Backend,
            WorkloadId = workload.WorkloadId,
            WorkloadName = workload.WorkloadName,
            Artifact = releasePinned
                ? specParams[GpProcessReleaseAdmission.WorkerImageParam]
                : workload.ArtifactReference,
            // A catalog-required native profile takes precedence over the workload's
            // declared profile so a native gdal.* step still routes to the GDAL worker;
            // otherwise fall back to the workload's own runtime profile.
            RuntimeProfile = requiredRuntimeProfile ?? workload.RuntimeProfile,
            // Carry the workload's required serving↔worker job-contract version onto the spec so the
            // dispatcher can gate submission against the target backend's supported version (ADR-0060 #3b).
            ContractVersion = GeoprocessingSpecBuilder.ResolveRequiredContractVersion(
                plan,
                workload.ContractVersion),
            Parameters = specParams
        };
    }

    private static void ValidatePlanStructure(AnalysisPlan plan)
        // Structural (dependency-graph) validation is shared with the headless
        // GP Devkit `honua gp plan` dry-run path via AnalysisPlanGraphValidator so
        // both reject the same malformed graphs (dangling/self deps, cycles) with
        // the same message.
        => AnalysisPlanGraphValidator.Validate(plan);

    private static void EnsurePlanExecutable(AnalysisPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.PlanId))
        {
            throw new GeoprocessingValidationException(
                "Plan identifier is required for job submission.");
        }

        if (plan.Steps.Count == 0)
        {
            throw new GeoprocessingValidationException(
                "Plan must contain at least one step for job submission.");
        }

        // A single execution job runs exactly one process (the dispatcher resolves
        // one process id from the spec), so a multi-step plan submitted directly
        // would silently execute only the first step and drop the rest. Reject it
        // rather than mislead: multi-step DAGs are executed by the workflow
        // orchestration engine, which decomposes the DAG into one single-step job
        // per node and submits those here. This keeps the direct submit path honest
        // for MCP/gRPC/OGC callers that author a plan by hand.
        if (plan.Steps.Count > 1)
        {
            throw new GeoprocessingValidationException(
                "Multi-step plans are not executable on the direct submit path: a job runs a single " +
                "process, so steps beyond the first would be silently dropped. Submit one process per " +
                "job, or use the workflow orchestration engine to execute a multi-step DAG.");
        }
    }

    private void EnsureProcessExecutionCapability(AnalysisPlan plan, bool trustedWorkflowSubmission)
    {
        var (violations, _) = DirectSubmitPlanValidator.Evaluate(plan, _processCatalog);
        var first = violations.FirstOrDefault(violation =>
            IsExecutionCapabilityViolation(violation.Code)
            && (!trustedWorkflowSubmission
                || !string.Equals(violation.Code, "WORKFLOW_ONLY_PROCESS", StringComparison.Ordinal)));
        if (first is not null)
        {
            throw new GeoprocessingValidationException(
                $"Plan cannot be submitted for execution: {first.Code} — {first.Message}");
        }
    }

    private static bool IsExecutionCapabilityViolation(string code)
        => code is "NO_EXECUTABLE_STEP"
            or "SYNC_ONLY_PROCESS"
            or "WORKFLOW_ONLY_PROCESS"
            or "PROCESS_UNAVAILABLE"
            or "UNCLASSIFIED_PROCESS"
            or "ASYNC_EXECUTION_UNSUPPORTED";

    private static bool IsTrustedWorkflowSubmission(
        IReadOnlyDictionary<string, string>? protocolMetadata,
        bool inheritsSubmitterSecurityContext)
        => inheritsSubmitterSecurityContext
            && protocolMetadata?.TryGetValue("orchestration.runId", out var workflowRunId) == true
            && !string.IsNullOrWhiteSpace(workflowRunId);

    private void EnsurePlanCatalogValid(AnalysisPlan plan, IProcessCatalog processCatalog)
    {
        var (violations, _) = ProcessPlanValidator.Validate(
            plan,
            processCatalog,
            _analyticsLimits);
        if (violations.Count == 0)
        {
            return;
        }

        foreach (var v in violations.Where(v => v.Code == "UNKNOWN_PROCESS"))
        {
            GeoprocessingServiceLog.UnknownProcessReferenced(_logger, v.FieldPath ?? "", v.Message);
        }

        var first = violations[0];
        throw new GeoprocessingValidationException(
            $"Plan failed catalog validation: {first.Code} — {first.Message}");
    }

    private List<ArtifactKind> DeriveArtifactKinds(AnalysisPlan plan)
    {
        var kinds = new List<ArtifactKind>();
        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(step.ProcessId))
            {
                continue;
            }

            if (_processCatalog.GetProcess(step.ProcessId) is not { } definition)
            {
                continue;
            }

            // Not a .Where(...) candidate: the filter predicate (!kinds.Contains(kind))
            // checks against `kinds` itself as it grows across iterations, so this is a
            // dedup-while-building accumulator rather than a pure filter over the input.
            foreach (var kind in (definition.OutputArtifactKinds).Where(kind => !kinds.Contains(kind)))
            {
                kinds.Add(kind);
            }
        }

        return kinds;
    }

    private List<string> DeriveSideEffects(AnalysisPlan plan)
    {
        var sideEffects = new List<string>();
        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(step.ProcessId))
            {
                continue;
            }

            if (_processCatalog.GetProcess(step.ProcessId) is { ExecutionTier: ProcessExecutionTier.Mutating })
            {
                sideEffects.Add(
                    $"Step '{step.StepId}' runs mutating process '{step.ProcessId}', which writes durable state (requires elevated authorization/approval).");
            }
            else if (step.ProcessId.StartsWith("sink.", StringComparison.Ordinal))
            {
                sideEffects.Add(
                    $"Step '{step.StepId}' runs sink process '{step.ProcessId}', which writes output to an external destination.");
            }
        }

        return sideEffects;
    }

    private static bool ContainsMutatingProcess(
        AnalysisPlan plan,
        IProcessCatalog processCatalog)
    {
        foreach (var step in plan.Steps)
        {
            if (step.Kind != AnalysisPlanStepKind.Geoprocess || string.IsNullOrWhiteSpace(step.ProcessId))
            {
                continue;
            }

            if (processCatalog.GetProcess(step.ProcessId) is { ExecutionTier: ProcessExecutionTier.Mutating })
            {
                return true;
            }
        }

        return false;
    }
}
