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

internal sealed partial class GeoprocessingJobService : IGeoprocessingJobService
{
    private readonly IExecutionJobStore? _jobStore;
    private readonly IUniversalProgressStore _progressStore;
    private readonly IReadOnlyList<IJobCancellationNotifier> _cancellationNotifiers;
    private readonly IProcessCatalog _processCatalog;
    private readonly AnalyticsLimits _analyticsLimits;
    private readonly GeoprocessingJobAuthorizer _authorizer;
    private readonly GeoprocessingJobDispatcher _dispatcher;
    private readonly CustomCodeJobSubmissionGate _customCodeGate;
    private readonly GeoprocessingJobArtifactService _artifacts;
    private readonly ILogger<GeoprocessingJobService> _logger;
    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _executorOptions;
    private readonly RbacOptions _rbacOptions;
    private readonly DurableJobSubstrateOptions _substrateOptions;
    private readonly PackReleaseProcessCatalog? _packCatalog;
    private readonly IOptionsMonitor<GpuPacksOptions>? _gpuPacksOptions;
    private readonly ILicenseEntitlementService? _licenseService;
    private readonly IOptionsMonitor<ExecutionAdmissionOptions>? _admissionOptions;

    public const string ConfirmHeavyOperationMetadataKey = "confirmHeavyOperation";

    public GeoprocessingJobService(
        IUniversalProgressStore progressStore,
        IEnumerable<IJobCancellationNotifier> cancellationNotifiers,
        IProcessCatalog processCatalog,
        GeoprocessingJobAuthorizer authorizer,
        GeoprocessingJobDispatcher dispatcher,
        CustomCodeJobSubmissionGate customCodeGate,
        GeoprocessingJobArtifactService artifacts,
        ILogger<GeoprocessingJobService> logger,
        IOptionsMonitor<GeoprocessingExecutorOptions> executorOptions,
        IExecutionJobStore? jobStore = null,
        IOptions<LimitsOptions>? limitsOptions = null,
        IOptions<RbacOptions>? rbacOptions = null,
        IOptions<DurableJobSubstrateOptions>? substrateOptions = null,
        IOptionsMonitor<GpuPacksOptions>? gpuPacksOptions = null,
        IOptionsMonitor<ExecutionAdmissionOptions>? admissionOptions = null)
    {
        _rbacOptions = rbacOptions?.Value ?? new RbacOptions();
        _substrateOptions = substrateOptions?.Value ?? new DurableJobSubstrateOptions();
        _packCatalog = customCodeGate.PackCatalog;
        _gpuPacksOptions = gpuPacksOptions;
        _licenseService = customCodeGate.LicenseService;
        _admissionOptions = admissionOptions;
        _progressStore = progressStore;
        _cancellationNotifiers = cancellationNotifiers.ToArray();
        _processCatalog = processCatalog;
        _authorizer = authorizer;
        _dispatcher = dispatcher;
        _customCodeGate = customCodeGate;
        _artifacts = artifacts;
        _logger = logger;
        _executorOptions = executorOptions;
        _analyticsLimits = limitsOptions?.Value.Analytics ?? new AnalyticsLimits();
        _jobStore = jobStore;
    }

    internal GeoprocessingJobService(
        IUniversalProgressStore progressStore,
        IEnumerable<IJobCancellationNotifier> cancellationNotifiers,
        IOperatorAuthorizationEvaluator authEvaluator,
        IOperatorApprovalEvaluator approvalEvaluator,
        IProcessCatalog processCatalog,
        ILogger<GeoprocessingJobService> logger,
        IOptionsMonitor<GeoprocessingExecutorOptions> executorOptions,
        IExecutionJobStore? jobStore = null,
        IJobQueue? jobQueue = null,
        IOptions<LimitsOptions>? limitsOptions = null,
        IExecutionJobDefinitionRegistry? workloadRegistry = null,
        IEnumerable<IBatchComputeBackend>? backends = null,
        IExecutionAdmissionEvaluator? admissionEvaluator = null,
        IGeoprocessingResultPackageStore? resultPackageStore = null,
        IScopedJobTokenIssuer? scopedJobTokenIssuer = null,
        IOptionsMonitor<CustomCodeOptions>? customCodeOptions = null,
        ICustomCodeCommitSignatureVerifier? customCodeSignatureVerifier = null,
        IGeoprocessingRasterSourceResolver? rasterSourceResolver = null,
        IOperationGateway? operationGateway = null,
        IOperatorScopeAuthorizer? scopeAuthorizer = null,
        ILayerAccessAuthorizer? layerAccessAuthorizer = null,
        IHttpContextAccessor? httpContextAccessor = null,
        IServiceScopeFactory? serviceScopeFactory = null,
        IPrincipalMembershipSource? principalMembershipSource = null,
        Honua.Core.Features.Operations.Abstractions.IOperationEnvelopeFactory? operationEnvelopeFactory = null,
        ExecutionAdmissionCoordinator? admissionCoordinator = null,
        IEnumerable<IJobTerminalCallback>? terminalCallbacks = null,
        GpProcessReleaseAdmission? releaseAdmission = null,
        ICloudFileStorage? customCodeArtifactStorage = null,
        IGeoprocessingHostRuntime? hostRuntime = null,
        IJobSecurityContextSealer? jobSecurityContextSealer = null,
        IOptionsMonitor<GpuPacksOptions>? gpuPacksOptions = null,
        ILicenseEntitlementService? licenseService = null,
        IOptionsMonitor<ExecutionAdmissionOptions>? admissionOptions = null,
        IJobWorkerPresence? workerPresence = null)
        : this(
            progressStore,
            cancellationNotifiers,
            processCatalog,
            new GeoprocessingJobAuthorizer(
                authEvaluator,
                approvalEvaluator,
                scopeAuthorizer ?? NullOperatorScopeAuthorizer.Instance,
                layerAccessAuthorizer ?? NullLayerAccessAuthorizer.Instance,
                // Always composed (never null): the submit-time layer read gate must not be
                // skippable by construction path. A caller that omits BOTH the accessor and
                // the scope factory gets a gate with no evaluable authorization context,
                // which denies layer-sourced plans rather than waving them through.
                new GeoprocessingLayerAccessGuard(
                    httpContextAccessor ?? new HttpContextAccessor(), serviceScopeFactory, logger),
                httpContextAccessor ?? new HttpContextAccessor(),
                logger,
                principalMembershipSource),
            new GeoprocessingJobDispatcher(
                logger,
                executorOptions,
                progressStore,
                jobQueue,
                workloadRegistry,
                backends,
                admissionEvaluator,
                new GeoprocessApprovalServices(operationGateway, operationEnvelopeFactory, jobSecurityContextSealer),
                admissionCoordinator,
                new RuntimeProfileAvailability(workloadRegistry, workerPresence))
            {
                HostRuntime = hostRuntime ?? ProcessEnvironmentHostRuntime.Instance,
            },
            new CustomCodeJobSubmissionGate(
                logger, scopedJobTokenIssuer, customCodeOptions, customCodeSignatureVerifier, releaseAdmission, workloadRegistry, customCodeArtifactStorage, null, licenseService),
            new GeoprocessingJobArtifactService(
                logger,
                executorOptions,
                processCatalog,
                resultPackageStore,
                rasterSourceResolver,
                terminalCallbacks: terminalCallbacks),
            logger,
            executorOptions,
            jobStore,
            limitsOptions,
            rbacOptions: null,
            substrateOptions: null,
            gpuPacksOptions: gpuPacksOptions,
            admissionOptions: admissionOptions)
    {
    }

    private TimeSpan ProgressRetention => _executorOptions.CurrentValue.ResultRetention;

    public Task EnsureCallerAuthorizedAsync(
        ClaimsPrincipal principal,
        OperatorResourceType resourceType,
        OperatorOperation operation,
        CancellationToken cancellationToken = default)
    {
        return _authorizer.EnsureAuthorizedAsync(principal, resourceType, operation, cancellationToken);
    }

    public Task EnsureCallerAuthorizedAsync(
        ClaimsPrincipal principal,
        OperatorAuthorizationRequest request,
        CancellationToken cancellationToken = default)
        => _authorizer.EnsureAuthorizedAsync(principal, request, cancellationToken);

    public Task EnsureGPServerExecutionAuthorizedAsync(
        ClaimsPrincipal principal, GPServerExecutionContext execution, CancellationToken cancellationToken = default)
        => _authorizer.EnsureGPServerExecutionAuthorizedAsync(principal, execution, cancellationToken);

    public Task<ExecutionJobRecord> SubmitGPServerJobAsync(
        AnalysisPlan plan, string? idempotencyKey, ClaimsPrincipal principal,
        GPServerExecutionContext execution, IReadOnlyDictionary<string, string>? protocolMetadata = null,
        CancellationToken cancellationToken = default)
        => SubmitJobCoreAsync(
            plan, idempotencyKey, principal, protocolMetadata, resumingApproved: false,
            submitterSecurityContext: null, inheritsSubmitterSecurityContext: false,
            processCatalog: _processCatalog, gpExecution: execution, cancellationToken: cancellationToken);

    public async Task<ExecutionJobRecord> GetGPServerJobAsync(
        string jobId, string serviceId, string? taskName, ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (!principal.IsInRole("scoped-api-key") && !principal.IsInRole("layer-write-key"))
        {
            return await GetJobAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
        }

        // Read the owned record before deriving any scoped authority. Generic entrypoints never
        // use this binding, and request-controlled protocol parameter bags cannot produce it.
        var job = await GetJobForTerminalAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
        if (HasGPServerJobGrant(job, serviceId, taskName, principal))
        {
            return job;
        }

        await _authorizer.EnsureAuthorizedAsync(principal, OperatorResourceType.Job, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);
        return job;
    }

    private static bool HasGPServerJobGrant(
        ExecutionJobRecord job, string serviceId, string? taskName, ClaimsPrincipal principal)
    {
        var binding = job.Spec.GPServerBinding;
        return binding is not null
            && job.Spec.Kind == ExecutionJobKind.Geoprocessing
            && string.Equals(job.Spec.Parameters.GetValueOrDefault(ExecutionJobParameterKeys.GeoprocessingProcessDefinitions),
                binding.ProcessId, StringComparison.Ordinal)
            && string.Equals(serviceId, binding.ServiceId, StringComparison.OrdinalIgnoreCase)
            && (taskName is null || string.Equals(taskName, binding.TaskName, StringComparison.OrdinalIgnoreCase))
            && new GPServerExecutionContext(binding.ServiceId, binding.TaskName, binding.ProcessId).IsGranted(principal);
    }

    public async Task<AnalysisResultPackage> GetGPServerJobResultsAsync(
        string jobId, string serviceId, string taskName, ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        await GetGPServerJobAsync(jobId, serviceId, taskName, principal, cancellationToken).ConfigureAwait(false);
        return await GetJobResultsForTerminalAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
    }

    public Task CancelGPServerJobAsync(
        string jobId, string serviceId, string? taskName, ClaimsPrincipal principal,
        bool isOrphanCleanup = false, CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, principal, requireApproval: !isOrphanCleanup,
            gpServiceId: serviceId, gpTaskName: taskName, cancellationToken: cancellationToken);

    public async Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
        AnalysisPlan plan,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (ContainsMutatingProcess(plan, _processCatalog))
        {
            await _authorizer.EnsureAuthorizedAsync(
                principal,
                OperatorResourceType.Process,
                OperatorOperation.ExecuteMutatingProcess,
                cancellationToken).ConfigureAwait(false);
        }

        // Evaluate both layer gates against the REQUESTING principal before workflow dispatch
        // switches to the synthesized orchestrator identity. The generic catalog gate covers
        // every declared LayerId parameter and its read/write operation; the enrichment
        // guard additionally resolves the indirect dataset layer and returns source/dataset
        // pins that close the publication-to-dispatch TOCTOU window.
        var requestedPlan = plan;
        plan = await AuthorizePlanAndSinkLayersAsync(plan, principal, cancellationToken)
            .ConfigureAwait(false);

        if (!MayRouteToGpuRuntime(plan))
        {
            await EnsureNativeWorkerAsync(plan, _processCatalog, cancellationToken).ConfigureAwait(false);
        }

        // The bound plan is RETURNED, not discarded. Authoring surfaces must persist it so a
        // later admin-carrying reconcile tick enforces the requester's bindings rather than
        // deriving new ones from the dataset's current target.
        plan = await _authorizer.EnsureLayerReadAccessAsync(plan, principal, cancellationToken)
            .ConfigureAwait(false);
        return JobInputLayerBinder.WithRequestedNames(plan, requestedPlan, _processCatalog);
    }

    private async Task<AnalysisPlan> AuthorizePlanAndSinkLayersAsync(
        AnalysisPlan plan,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var resolved = (await _authorizer.InputLayers.ResolveNamesAsync(plan, new(_processCatalog, principal), cancellationToken)
            .ConfigureAwait(false)).Plan;
        await _authorizer.EnsurePlanLayerAccessAsync(principal, resolved, _processCatalog, cancellationToken)
            .ConfigureAwait(false);
        await _authorizer.EnsureSinkDestinationsAuthorizedAsync(resolved, principal, cancellationToken)
            .ConfigureAwait(false);
        return resolved;
    }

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

    public Task<ExecutionJobRecord> SubmitJobAsync(
        AnalysisPlan plan,
        string? idempotencyKey,
        ClaimsPrincipal principal,
        IReadOnlyDictionary<string, string>? protocolMetadata = null,
        CancellationToken cancellationToken = default)
        => SubmitJobCoreAsync(
            plan, idempotencyKey, principal, protocolMetadata, resumingApproved: false,
            submitterSecurityContext: null, inheritsSubmitterSecurityContext: false,
            processCatalog: _processCatalog, cancellationToken: cancellationToken);

    public Task<ExecutionJobRecord> SubmitProtocolJobAsync(
        AnalysisPlan plan,
        string? idempotencyKey,
        ClaimsPrincipal principal,
        IProcessCatalog protocolCatalog,
        IReadOnlyDictionary<string, string>? protocolMetadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protocolCatalog);
        return SubmitJobCoreAsync(
            plan, idempotencyKey, principal, protocolMetadata, resumingApproved: false,
            submitterSecurityContext: null, inheritsSubmitterSecurityContext: false,
            processCatalog: protocolCatalog, cancellationToken: cancellationToken);
    }

    public Task<ExecutionJobRecord> SubmitJobWithSecurityContextAsync(
        AnalysisPlan plan,
        string? idempotencyKey,
        ClaimsPrincipal principal,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        JobSecurityContext? submitterSecurityContext,
        CancellationToken cancellationToken = default)
        => SubmitJobCoreAsync(
            plan, idempotencyKey, principal, protocolMetadata, resumingApproved: false,
            submitterSecurityContext, inheritsSubmitterSecurityContext: true,
            processCatalog: _processCatalog, cancellationToken: cancellationToken);

    // Security-context strings on a staged raster are correlation metadata and are never authorization by themselves.
    private async Task EnsureTypedRasterExecutionSupportedAsync(
        AnalysisPlan plan,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        JobSecurityContext? submitterSecurityContext,
        bool inheritsSubmitterSecurityContext,
        CancellationToken cancellationToken)
    {
        var durableSources = plan.Steps
            .SelectMany(step => step.RasterSources.Values)
            .Where(source => source is not InlineRasterSourceDescriptor)
            .ToArray();
        if (durableSources.Length == 0)
        {
            return;
        }

        if (!inheritsSubmitterSecurityContext
            || submitterSecurityContext is null
            || _jobStore is null
            || protocolMetadata?.TryGetValue("orchestration.runId", out var workflowRunId) != true
            || string.IsNullOrWhiteSpace(workflowRunId)
            || durableSources.Any(source => source is not StagedArtifactRasterSourceDescriptor))
        {
            GeoprocessingJobArtifactService.EnsureTypedRasterExecutionSupported(plan);
            return;
        }

        foreach (var staged in durableSources.Cast<StagedArtifactRasterSourceDescriptor>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await HasTrustedWorkflowArtifactLineageAsync(
                    staged,
                    workflowRunId,
                    submitterSecurityContext,
                    cancellationToken).ConfigureAwait(false))
            {
                GeoprocessingJobArtifactService.EnsureTypedRasterExecutionSupported(plan);
                return;
            }
        }
    }

    private async Task<bool> HasTrustedWorkflowArtifactLineageAsync(
        StagedArtifactRasterSourceDescriptor source,
        string workflowRunId,
        JobSecurityContext submitterSecurityContext,
        CancellationToken cancellationToken)
    {
        if (!TryParseWorkflowArtifactReference(source.ArtifactReference, out var upstreamJobId, out var artifactIndex)
            || source.Provider is null
            || source.StoreReference is null
            || source.ObjectKey is null
            || source.DeclaredDimensions is null
            || source.Content.Checksum is null
            || !string.Equals(
                source.SecurityContext.TenantId,
                GeoprocessingJobArtifactService.CreateOpaqueTenantReference(submitterSecurityContext.TenantId),
                StringComparison.Ordinal)
            || !string.Equals(
                source.SecurityContext.AuthorizationSnapshotReference,
                $"workflow:{workflowRunId}:submitter",
                StringComparison.Ordinal))
        {
            return false;
        }

        var upstreamJob = await _jobStore!.GetAsync(upstreamJobId, cancellationToken).ConfigureAwait(false);
        if (upstreamJob is null
            || upstreamJob.Status != ExecutionJobStatus.Succeeded
            || artifactIndex < 0
            || artifactIndex >= upstreamJob.ArtifactReferences.Count
            || !upstreamJob.Spec.Parameters.TryGetValue("orchestration.runId", out var upstreamRunId)
            || !string.Equals(upstreamRunId, workflowRunId, StringComparison.Ordinal)
            || !SecurityIdentitiesMatch(upstreamJob.Audit.SubmitterSecurityContext, submitterSecurityContext)
            || !RasterOutputJson.TryDeserialize(upstreamJob.ArtifactReferences[artifactIndex], out var output)
            || output is not StagedObjectRasterOutputDescriptor stagedOutput
            || !RasterOutputDescriptorValidator.Validate(stagedOutput).IsValid
            || !string.Equals(stagedOutput.JobId, upstreamJob.OperationId, StringComparison.Ordinal)
            || stagedOutput.AttemptNumber != upstreamJob.AttemptCount)
        {
            return false;
        }

        return StagedSourceMatchesOutput(source, stagedOutput);
    }

    private static bool TryParseWorkflowArtifactReference(
        string artifactReference,
        out string jobId,
        out int artifactIndex)
    {
        const string marker = ":artifact:";
        jobId = string.Empty;
        artifactIndex = -1;
        var markerIndex = artifactReference.LastIndexOf(marker, StringComparison.Ordinal);
        if (markerIndex <= 0
            || !int.TryParse(
                artifactReference.AsSpan(markerIndex + marker.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var oneBasedIndex)
            || oneBasedIndex <= 0)
        {
            return false;
        }

        jobId = artifactReference[..markerIndex];
        artifactIndex = oneBasedIndex - 1;
        return true;
    }

    private static bool SecurityIdentitiesMatch(JobSecurityContext? left, JobSecurityContext right)
        => left is not null
            && !string.IsNullOrWhiteSpace(right.PrincipalId)
            && string.Equals(left.PrincipalId, right.PrincipalId, StringComparison.Ordinal)
            && string.Equals(left.TenantId, right.TenantId, StringComparison.Ordinal);

    private static bool StagedSourceMatchesOutput(
        StagedArtifactRasterSourceDescriptor source,
        StagedObjectRasterOutputDescriptor output)
    {
        var sourceChecksum = source.Content.Checksum!;
        var outputChecksum = output.Content.Checksum!;
        var dimensions = source.DeclaredDimensions!;
        var grid = output.Grid;
        return source.Provider == output.Provider
            && string.Equals(source.StoreReference, output.StoreReference, StringComparison.Ordinal)
            && string.Equals(source.ObjectKey, output.ObjectKey, StringComparison.Ordinal)
            && source.Content.SizeBytes == output.Content.SizeBytes
            && string.Equals(source.Content.MediaType, output.Content.MediaType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(sourceChecksum.Algorithm, outputChecksum.Algorithm, StringComparison.Ordinal)
            && string.Equals(sourceChecksum.Value, outputChecksum.Value, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                source.Version,
                $"{outputChecksum.Algorithm}:{outputChecksum.Value}",
                StringComparison.OrdinalIgnoreCase)
            && grid is not null
            && dimensions.Width == grid.Width
            && dimensions.Height == grid.Height
            && dimensions.BandCount == grid.BandCount
            && dimensions.BitsPerSample == grid.BitsPerSample
            && source.DeclaredPixelScale == grid.PixelScale;
    }

    private async Task<ExecutionJobRecord> SubmitJobCoreAsync(
        AnalysisPlan plan,
        string? idempotencyKey,
        ClaimsPrincipal principal,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        bool resumingApproved,
        JobSecurityContext? submitterSecurityContext,
        bool inheritsSubmitterSecurityContext,
        IProcessCatalog processCatalog,
        GPServerExecutionContext? gpExecution = null,
        CancellationToken cancellationToken = default)
    {
        // Resolve the submitter's row/field security identity once, before any gate can
        // divert the submission onto the approval lane. The approval lane persists
        // it on the proposal, so a job resumed hours later still resolves the ORIGINAL
        // submitter's RLS predicate and field mask rather than the identity-only principal
        // the resume path reconstructs from Audit.RequestedBy.
        var membershipResult = await _authorizer.ResolveSubmitterSecurityContextAsync(
                principal,
                submitterSecurityContext,
                inheritsSubmitterSecurityContext,
                reportSnapshotFallback: resumingApproved,
                rbacOptions: _rbacOptions,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var resolvedSecurityContext = membershipResult.Context;
        var ownerId = resumingApproved || inheritsSubmitterSecurityContext
            ? resolvedSecurityContext.OwnerActorId
            : JobOwnershipSecurity.ResolveOwner(principal);
        if (!resumingApproved && !inheritsSubmitterSecurityContext && ownerId is not null)
        {
            resolvedSecurityContext = resolvedSecurityContext with { PrincipalId = ownerId };
        }

        // Identity the RESOURCE gates below are evaluated against. For an ordinary submit that
        // is the caller. For an approval resume it is the restored submitter snapshot, because
        // BuildResumePrincipal carries only a name — evaluating the resume principal directly
        // would deny every authorized resume, and skipping the gates (the previous behavior)
        // let a proposal that waited out a permission change execute anyway. A proposal can sit
        // pending indefinitely: the submitter's layer grant can be revoked, the stored numeric
        // layer id can be rebound to a different restricted layer, or update/delete authority
        // can be withdrawn, all after the proposal was authorized. Re-evaluating the CURRENT
        // grants against the persisted submitter identity — the same identity the worker will
        // read under — closes that window.
        var authorizationPrincipal = resumingApproved || inheritsSubmitterSecurityContext
            ? JobSecurityContextCapture.Restore(resolvedSecurityContext)
            : principal;

        // Centralize submit-path authorization here so every adapter (GPServer,
        // OGC Processes, MCP, and the AnalysisContent run/rerun paths) is gated
        // through the shared pipeline rather than relying on caller discipline.
        // Adapters that already call EnsureCallerAuthorizedAsync before
        // submit stay correct — this evaluation is idempotent and never
        // double-fails an authorized caller.
        if (gpExecution is null)
        {
            await _authorizer.EnsureAuthorizedAsync(
                resumingApproved ? authorizationPrincipal : principal,
                OperatorResourceType.Process,
                OperatorOperation.Execute,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _authorizer.EnsureGPServerExecutionAuthorizedAsync(principal, gpExecution, cancellationToken)
                .ConfigureAwait(false);
            // The resolved task is the execution boundary. A grant for one task may not
            // authorize another step, even when an adapter supplies additional metadata.
            if (plan.Steps.Count == 0 || plan.Steps.Any(step =>
                !string.Equals(step.ProcessId, gpExecution.ProcessId, StringComparison.Ordinal)))
            {
                throw new GeoprocessingAuthorizationException(false,
                    "The submitted plan does not match the authorized GPServer process.",
                    OperatorResourceType.Process, OperatorOperation.Execute);
            }
        }

        ValidatePlanStructure(plan);
        EnsurePlanExecutable(plan);

        var requestedPlan = plan;
        var inputPlan = await _authorizer.InputLayers
            .ResolveNamesAsync(plan, new(processCatalog, authorizationPrincipal), cancellationToken).ConfigureAwait(false);
        plan = inputPlan.Plan;

        // Custom-code submissions are parameter-driven: the catalog step is only a
        // resource-scope carrier and is not dispatched as the job's executable process.
        // Keep the capability gate on every catalog-executed submission, including the
        // trusted workflow lane, while preserving that explicit custom-code boundary.
        var isCustomCode = CustomCodeSubmitValidator.IsCustomCodeSubmission(protocolMetadata);
        if (!isCustomCode)
        {
            EnsureProcessExecutionCapability(plan, IsTrustedWorkflowSubmission(
                protocolMetadata,
                inheritsSubmitterSecurityContext));
        }
        _artifacts.ValidateRasterSources(plan, cancellationToken);

        // Refuse client-supplied durable raster descriptors before any further processing.
        // Workflow bindings are admitted only after server-side durable-lineage verification;
        // catalog resolution below and bounded inline sources remain the other trusted paths.
        await EnsureTypedRasterExecutionSupportedAsync(
            plan,
            protocolMetadata,
            resolvedSecurityContext,
            inheritsSubmitterSecurityContext,
            cancellationToken).ConfigureAwait(false);

        // Protocol metadata lands on the same durable parameter bag the operator's workload
        // definition, the server's own stamps and the compute backends use. Refuse request
        // metadata in those namespaces here, in the shared path and before the approval lane can
        // persist it, so no adapter can carry such a key into the job spec. Server-owned
        // keys are stamped further down, after this check.
        if (GeoprocessingReservedParameterPolicy.FindReservedKey(protocolMetadata, inheritsSubmitterSecurityContext)
            is { } reservedKey)
        {
            var displayKey = LogValueRedactor.SanitizeForLog(reservedKey);
            GeoprocessingServiceLog.ReservedMetadataKeyRejected(_logger, displayKey);
            throw new GeoprocessingValidationException(
                $"Job metadata key '{displayKey}' uses a parameter namespace reserved for the server and the workload definition.");
        }

        // A custom-code job is param-driven (the user code runs in the Batch
        // container, not against the built-in process catalog), so it carries no
        // catalog process to validate; the customcode.* parameters are validated by
        // the custom-code submit gate below instead. Ordinary jobs still go through
        // the catalog validator.
        if (isCustomCode)
        {
            // A custom-code submission runs operator-supplied code and therefore
            // requires a dedicated, higher-privilege authorization ON TOP OF the baseline
            // Process.Execute gate above. Without this, any Process.Execute caller could
            // submit allowlisted custom code under the default OrgAllowlist/SignedOnly
            // policies (the prior custom-code-specific who-gate fired only under
            // RepoPolicy.Open). This runs at submission time, before the job is accepted,
            // and is ADDITIVE to the repo-allowlist/signing gates the submit gate enforces.
            // The approval lane never persists a custom-code proposal, so resumingApproved
            // is always false here.
            if (!resumingApproved)
            {
                await _authorizer.EnsureAuthorizedAsync(
                    principal,
                    OperatorResourceType.Process,
                    OperatorOperation.ExecuteCustomCode,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            EnsurePlanCatalogValid(plan, processCatalog);

            if (!TryResolveManagedPack(plan, out _, out _)
                && RasterGpuRoutingPolicy.IsRasterOrSurfacePlan(plan))
            {
                RasterGpuRoutingPolicy.ValidateEarlySyntax(
                    plan,
                    _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions(),
                    IsGpuRasterEntitled(),
                    protocolMetadata);
            }
        }

        // A rasterId is a catalog reference even though its catalog parameter is a 64-bit text
        // value rather than LayerId. Resolve only the registration metadata here and bind its
        // owning layer onto the plan, so the generic scope/RBAC gate below authorizes that layer
        // BEFORE CatalogRasterSourceResolver reads any cloud bytes. Unknown registrations and
        // rasterId/layerId mismatches fail through the same generic authorization channel.
        plan = await _artifacts.BindRasterSourceLayerIdsAsync(plan, cancellationToken)
            .ConfigureAwait(false);

        // Evaluate the mutating-process tier unconditionally — including for custom-code
        // submissions, which skip catalog validation. Nothing else asserts that a custom-code
        // plan carries no executable mutating Geoprocess step, so running this for both
        // branches closes the gap where a mutating catalog step smuggled onto a custom-code
        // submission would never face the ExecuteMutatingProcess gate.
        // Runs on the resume lane too, against the restored submitter identity: an approved
        // proposal must not retain update/delete authority that was withdrawn while it waited.
        try
        {
            if (ContainsMutatingProcess(plan, processCatalog))
            {
                await _authorizer.EnsureAuthorizedAsync(
                    authorizationPrincipal,
                    OperatorResourceType.Process,
                    OperatorOperation.ExecuteMutatingProcess,
                    cancellationToken).ConfigureAwait(false);
            }

            // Generic per-layer authorization for every declared catalog-layer parameter.
            // This runs before a durable record is created and is re-evaluated on approval resume
            // against the restored submitter snapshot, so a revoked grant or rebound numeric id
            // cannot inherit the proposal-time decision.
            await _authorizer
                .EnsurePlanLayerAccessAsync(authorizationPrincipal, plan, processCatalog, cancellationToken)
                .ConfigureAwait(false);
            await _authorizer
                .EnsureSinkDestinationsAuthorizedAsync(plan, authorizationPrincipal, cancellationToken)
                .ConfigureAwait(false);

            // The enrichment-specific guard additionally resolves its indirect dataset layer and
            // stamps source/dataset pins onto the plan. On approval resume the stored
            // proposal already carries those live-requester bindings; the executor enforces them,
            // while the generic gate above still rechecks every directly declared layer reference.
            if (!resumingApproved)
            {
                plan = await _authorizer
                    .EnsureLayerReadAccessAsync(plan, authorizationPrincipal, cancellationToken)
                    .ConfigureAwait(false);
            }

            resolvedSecurityContext = await _authorizer.InputLayers.RecordGrantedLayersAsync(
                inputPlan with { Plan = plan }, new(processCatalog, authorizationPrincipal, resolvedSecurityContext), cancellationToken).ConfigureAwait(false);
            requestedPlan = JobInputLayerBinder.WithRequestedNames(plan, requestedPlan, processCatalog);
        }
        catch (GeoprocessingAuthorizationException ex)
            when (membershipResult.HasRemovedRoles)
        {
            GeoprocessingServiceLog.SubmitterMembershipNoLongerAuthorizes(
                _logger,
                resolvedSecurityContext.PrincipalId ?? "unknown");
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                "The submitter's current role membership no longer authorizes this deferred operation.",
                ex.ResourceType,
                ex.Operation,
                AuthorizationDenialReason.StalePrincipalMembership);
        }

        // Every job is owned by its tenant and durable submitter (a subject or an API-key id).
        // Refuse a submission without one here, before the approval lane can persist a proposal
        // that could never be resumed and before any job record exists.
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            if (principal.Identity?.IsAuthenticated != true)
            {
                throw new GeoprocessingAuthorizationException(
                    requiresAuthentication: true,
                    "Authentication is required to submit a job.",
                    OperatorResourceType.Process,
                    OperatorOperation.Execute);
            }

            throw new GeoprocessingValidationException("A durable submitter identity is required for job submissions.");
        }

        // The job id does not depend on the selected workload. Compute it first so an
        // incompatible image set can still acknowledge an already-accepted keyed job.
        var resolvedKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey;
        var jobId = CreateJobId(resolvedKey, ownerId, resolvedSecurityContext.TenantId);
        var legacyTenantJobId = resolvedKey is not null && !resumingApproved
            && !inheritsSubmitterSecurityContext && resolvedSecurityContext.TenantId is not null
            && _authorizer.CaptureReadScope(principal, _rbacOptions).IncludesLegacy
                ? CreateJobId(resolvedKey, ownerId, null) : null;
        // Work nothing here can run is refused before approval, so no proposal is stored for it.
        var checksNativeWorkerAfterRouting = MayRouteToGpuRuntime(plan);
        if (!isCustomCode
            && !checksNativeWorkerAfterRouting
            && await FindUnservedNativeProcessAsync(plan, processCatalog, cancellationToken).ConfigureAwait(false) is { } unservedProcessId
            && (resolvedKey is null || !await ConfirmKeyedReplayAsync(cancellationToken).ConfigureAwait(false)))
        {
            throw NativeWorkerMissing(unservedProcessId);
        }

        if (!resumingApproved)
        {
            await EnsureApprovedAsync(
                principal, requestedPlan, idempotencyKey, protocolMetadata, isCustomCode,
                resolvedSecurityContext, processCatalog, gpExecution, cancellationToken)
                .ConfigureAwait(false);
        }

        var jobStore = RequireJobStore();
        // Resolve once so replay compares the same effective controls that BuildSpec persists.
        // Workload defaults also apply when the caller omits a control, and declared workload
        // values override request metadata. This read has no admission or dispatch side effects.
        var requiredRuntimeProfile = isCustomCode
            ? CustomCodeJobContract.RuntimeProfile
            : ResolveRequiredRuntimeProfile(plan, processCatalog);
        var requestFingerprint = CreateRequestFingerprint(requestedPlan);
        var workload = await _dispatcher.ResolveWorkloadAsync(
            isCustomCode,
            requiredRuntimeProfile,
            cancellationToken,
            resolvedKey is null ? null : ConfirmKeyedReplayAsync).ConfigureAwait(false);
        // A release replay uses its persisted workload controls, even if the registry's
        // first matching runtime or the live process binding now points elsewhere.
        var effectiveProtocolMetadata = protocolMetadata?.ContainsKey(GpProcessReleaseAdmission.ProcessParam) == true
            ? protocolMetadata
            : ResolveEffectiveProtocolControls(protocolMetadata, workload);

        Task<bool> ConfirmKeyedReplayAsync(CancellationToken replayToken)
            => ConfirmKeyedReplayAsyncCore(RequireJobStore(), (jobId, legacyTenantJobId, resolvedKey!), replayToken);

        // Resolve authorized existing submissions before charging admission/quota or
        // minting new side effects: a caller-supplied idempotency key whose
        // job already exists short-circuits here, before raster-source resolution,
        // custom-code token minting, and the admission/quota gate below run again for a
        // request that was already accepted. Without this early check, an otherwise valid
        // replay (the client never saw the first response, or is proactively deduplicating)
        // could be denied at quota even though the original submission already succeeded.
        // Without an idempotency key, CreateJobId minted a fresh random id above, so this
        // lookup would never find a match — skip the round trip on that (default) path.
        if (resolvedKey is not null)
        {
            var existingByKey = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (existingByKey != null)
            {
                EnsureMatchingIdempotentRequest(
                    existingByKey, requestFingerprint, ownerId, resolvedSecurityContext.TenantId, effectiveProtocolMetadata);
                EnsureGPServerReplayBinding(existingByKey, gpExecution, principal);
                existingByKey = await _dispatcher.RepairLocalDispatchAsync(existingByKey, jobStore, cancellationToken)
                    .ConfigureAwait(false);
                EnsureSubmissionDidNotRollback(existingByKey);
                GeoprocessingServiceLog.JobSubmittedIdempotent(_logger, jobId);
                return existingByKey;
            }

            if (legacyTenantJobId is not null
                && await jobStore.GetAsync(legacyTenantJobId, cancellationToken).ConfigureAwait(false) is { } legacyTenantJob)
            {
                EnsureMatchingIdempotentRequest(
                    legacyTenantJob, requestFingerprint, ownerId, null, effectiveProtocolMetadata);
                EnsureGPServerReplayBinding(legacyTenantJob, gpExecution, principal);
                legacyTenantJob = await _dispatcher.RepairLocalDispatchAsync(legacyTenantJob, jobStore, cancellationToken)
                    .ConfigureAwait(false);
                EnsureSubmissionDidNotRollback(legacyTenantJob);
                return legacyTenantJob;
            }

            // A keyed job written before ids were scoped by tenant and owner lives under the
            // key-only id. Replay it to its own submitter and refuse the key to anyone else, so a
            // retry that crosses that change does not execute the same request twice. Only a live
            // caller can prove ownership of such a record; deferred lanes refuse the key.
            var priorFormat = await jobStore
                .GetAsync(JobOwnershipSecurity.CreatePriorFormatJobId("gp", resolvedKey), cancellationToken)
                .ConfigureAwait(false);
            if (priorFormat != null)
            {
                EnsureMatchingIdempotentRequest(
                    priorFormat,
                    requestFingerprint,
                    ownedByCaller: !resumingApproved
                        && !inheritsSubmitterSecurityContext
                        && JobOwnershipSecurity.MatchesPriorFormatSubmitter(
                            priorFormat.Audit, principal, legacyTenantJobId is not null
                                && priorFormat.Audit.SubmitterSecurityContext?.TenantId is null
                                    ? null : resolvedSecurityContext.TenantId),
                    effectiveProtocolMetadata);
                EnsureGPServerReplayBinding(priorFormat, gpExecution, principal);
                priorFormat = await _dispatcher.RepairLocalDispatchAsync(priorFormat, jobStore, cancellationToken)
                    .ConfigureAwait(false);
                EnsureSubmissionDidNotRollback(priorFormat);
                GeoprocessingServiceLog.JobSubmittedIdempotent(_logger, priorFormat.OperationId);
                return priorFormat;
            }
        }

        // Resolve any native raster/surface step that references a registered catalog
        // raster by layerId/rasterId to an immutable metadata-only descriptor.
        // The fingerprint above is computed on the caller's original (reference-carrying)
        // plan so idempotency keys map to the request, not provider metadata; the spec
        // below carries no raster payload bytes.
        plan = await _artifacts.ResolveRasterSourcesAsync(
                plan,
                resolvedSecurityContext,
                jobId,
                cancellationToken)
            .ConfigureAwait(false);

        var specParams = protocolMetadata != null
            ? new Dictionary<string, string>(protocolMetadata)
            : new Dictionary<string, string>();
        // Remember which entries came from request metadata: every key added to the bag from
        // here on is server-stamped, and the workload merge in BuildSpec treats the two differently.
        var requestMetadataKeys = new HashSet<string>(specParams.Keys, StringComparer.Ordinal);

        // Phase 0/1 auth spine: pin the submitter's owner snapshot when the job
        // declares a custom-code resource scope. The declared scope is validated to
        // be ⊆ what the submitter can reach; anything beyond is rejected, so the
        // durable snapshot can only ever attenuate (never widen) the scoped-job
        // callback token. Behavior is unchanged for ordinary jobs.
        CustomCodeOwnerScope? ownerScope;
        string? mintedCustomCodeToken = null;
        ActiveManagedPackRelease? activeManagedPack = null;
        AnalysisPlanStep? managedPackStep = null;
        PackComputeEstimate? managedPackEstimate = null;
        if (!isCustomCode)
        {
            TryResolveManagedPack(plan, out activeManagedPack, out managedPackStep);
        }

        if (isCustomCode)
        {
            (ownerScope, mintedCustomCodeToken, workload) = await _customCodeGate.ValidateMintAndInjectAsync(
                new CustomCodeSubmission(jobId, principal, specParams, resolvedSecurityContext),
                workload, cancellationToken).ConfigureAwait(false);
        }
        else if (activeManagedPack is not null && managedPackStep is not null)
        {
            var gpuOpts = _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions();
            managedPackEstimate = PackAdmissionValidator.ValidateAndEstimate(
                managedPackStep.Inputs,
                protocolMetadata,
                activeManagedPack.Pack,
                gpuOpts);

            var heavyOperationConfirmed = resumingApproved
                || (protocolMetadata is not null
                    && protocolMetadata.TryGetValue(ConfirmHeavyOperationMetadataKey, out var confirmRaw)
                    && string.Equals(confirmRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
            if (managedPackEstimate.RequiresMcpConfirmation && !heavyOperationConfirmed)
            {
                throw new GeoprocessingApprovalRequiredException(
                    "gp.heavy-gpu-operation",
                    $"Heavy GPU operation ({managedPackEstimate.EstimatedTiles} tiles, {managedPackEstimate.EstimatedGpuMinutes:F2} GPU-minutes) "
                    + $"exceeds the automatic threshold ({gpuOpts.McpConfirmationThresholdGpuMinutes:F1} GPU-minutes) "
                    + "and requires explicit heavy-operation confirmation or human approval via proposal.");
            }

            (ownerScope, workload) = await _customCodeGate.PrepareManagedPackAsync(
                jobId,
                principal,
                specParams,
                resolvedSecurityContext,
                activeManagedPack,
                managedPackStep.Inputs,
                gpuOpts,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Legacy string-format declared-scope capture (no custom-code runtime
            // marker) — preserved for the Phase-0 metadata path.
            ownerScope = CustomCodeOwnerScopeCapture.TryCapture(
                principal,
                protocolMetadata,
                globalDataEditorRoles: null,
                out var scopeRejection);
            if (scopeRejection is not null)
            {
                GeoprocessingServiceLog.DeclaredScopeRejected(_logger, scopeRejection);
                throw new GeoprocessingValidationException(scopeRejection);
            }
        }

        var rasterGpuOptions = _gpuPacksOptions?.CurrentValue ?? new GpuPacksOptions();
        var isRasterGpuPolicyApplicable = !isCustomCode
            && activeManagedPack is null
            && RasterGpuRoutingPolicy.IsRasterOrSurfacePlan(plan);
        var rasterGpuEscalated = false;
        var isAdminOverride = principal.IsInRole("admin");
        AnalysisPlanStep? rasterTargetStep = null;
        CustomCodeOwnerScope? pendingRasterGpuOwnerScope = null;
        ExecutionJobDefinition? pendingRasterGpuWorkload = null;
        Dictionary<string, string>? pendingRasterGpuParams = null;

        if (isRasterGpuPolicyApplicable)
        {
            rasterTargetStep = plan.Steps.FirstOrDefault(static s =>
                s.Kind == AnalysisPlanStepKind.Geoprocess && !string.IsNullOrWhiteSpace(s.ProcessId));
            var rasterRouting = RasterGpuRoutingPolicy.Evaluate(
                plan,
                rasterGpuOptions,
                IsGpuRasterEntitled(),
                gpuSlotAvailable: true,
                protocolMetadata,
                isAdminOverride);
            specParams[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey] = rasterRouting.SelectedRuntime;
            specParams[RasterGpuRoutingPolicy.RoutingReasonParameterKey] = rasterRouting.RoutingReason;
            GpuTelemetry.RecordRoutingDecision(
                rasterTargetStep?.ProcessId ?? "unknown",
                rasterRouting.SelectedRuntime,
                rasterRouting.RoutingReason);

            if (string.Equals(rasterRouting.SelectedRuntime, RuntimeProfiles.GpuPack, StringComparison.Ordinal)
                && rasterTargetStep is not null)
            {
                var requiredContractVersion = GeoprocessingSpecBuilder.ResolveRequiredContractVersion(
                    plan,
                    CustomCodeJobContract.ContractVersion);
                if (requiredContractVersion > CustomCodeJobContract.ContractVersion
                    && !string.Equals(rasterRouting.RoutingReason, RasterGpuRoutingPolicy.ReasonCallerGpuTier, StringComparison.Ordinal))
                {
                    specParams[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey] = RuntimeProfiles.Native;
                    specParams[RasterGpuRoutingPolicy.RoutingReasonParameterKey] =
                        RasterGpuRoutingPolicy.ReasonGpuContractVersionUnsupportedFallbackNative;
                    GpuTelemetry.RecordFallbackToCpu(
                        rasterTargetStep.ProcessId ?? "unknown",
                        RasterGpuRoutingPolicy.ReasonGpuContractVersionUnsupportedFallbackNative);
                }
                else
                {
                    rasterGpuEscalated = true;
                    requiredRuntimeProfile = RuntimeProfiles.GpuPack;
                    (pendingRasterGpuOwnerScope, pendingRasterGpuWorkload, pendingRasterGpuParams) =
                        await _customCodeGate.PrepareBuiltInRasterGpuAsync(
                            jobId,
                            principal,
                            resolvedSecurityContext,
                            rasterTargetStep,
                            rasterGpuOptions,
                            cancellationToken,
                            requiredContractVersion).ConfigureAwait(false);
                    workload = pendingRasterGpuWorkload;
                }
            }

            if (!rasterGpuEscalated && checksNativeWorkerAfterRouting)
            {
                await EnsureNativeWorkerAsync(plan, processCatalog, cancellationToken).ConfigureAwait(false);
            }
        }

        var partitionKey = string.IsNullOrWhiteSpace(resolvedSecurityContext.TenantId)
            ? null
            : resolvedSecurityContext.TenantId;
        var catalogResources = isCustomCode ? GpResourceProfile.Empty : ResolveCatalogResources(plan, processCatalog);
        GpResourceProfile resourceProfile;
        double costWeight;
        var cpuFallbackProfile = catalogResources;
        var cpuFallbackCostWeight = (double)Math.Max(plan.Steps.Count, catalogResources.Vcpus ?? 1);
        var isGpuJob = activeManagedPack is not null;
        if (activeManagedPack is not null)
        {
            var gpuRes = activeManagedPack.Pack.GpuResources;
            resourceProfile = new GpResourceProfile
            {
                GpuCount = gpuRes.GpuCount,
                Vcpus = gpuRes.Vcpus,
                MemoryMib = gpuRes.MemoryMib,
                TimeoutSeconds = gpuRes.MaxTimeoutSeconds,
                RetryAttempts = gpuRes.MaxRetryAttempts,
            };
            var estimatedGpuMinutes = managedPackEstimate?.EstimatedGpuMinutes ?? 1.0;
            var gpuCostPerMinute = _admissionOptions?.CurrentValue.GpuCostWeightPerGpuMinute ?? 2.0;
            costWeight = Math.Max(
                gpuRes.GpuCount * 4.0,
                Math.Round(estimatedGpuMinutes * gpuCostPerMinute, 2, MidpointRounding.AwayFromZero));
        }
        else if (rasterGpuEscalated)
        {
            (cpuFallbackProfile, cpuFallbackCostWeight) = ResolveAdmissionResources(plan, specParams, catalogResources);
            var maxGpuTimeout = Math.Clamp(rasterGpuOptions.RasterGpuMaxTimeoutSeconds, 60, 7200);
            var clampedGpuTimeout = cpuFallbackProfile.TimeoutSeconds is { } requestedTimeout && requestedTimeout > 0
                ? Math.Min(requestedTimeout, maxGpuTimeout)
                : maxGpuTimeout;
            resourceProfile = new GpResourceProfile
            {
                GpuCount = 1,
                Vcpus = cpuFallbackProfile.Vcpus ?? 4,
                MemoryMib = cpuFallbackProfile.MemoryMib ?? 14_336,
                TimeoutSeconds = clampedGpuTimeout,
            };
            costWeight = Math.Max(4.0, cpuFallbackCostWeight);
            isGpuJob = true;
        }
        else
        {
            if (specParams.ContainsKey(GpResourceProfile.GpuCountRequestKey))
            {
                throw new GeoprocessingValidationException(
                    $"Parameter '{GpResourceProfile.GpuCountRequestKey}' is not permitted on non-GPU jobs; "
                    + "GPU allocation is governed by release-pinned GPU packs or bounded raster computeTier.");
            }

            (resourceProfile, costWeight) = ResolveAdmissionResources(plan, specParams, catalogResources);
            isGpuJob = false;
        }
        var priority = ResolvePriority(specParams);

        // Admission reads the durable active set and the record is created afterwards; the window
        // between them is fenced cluster-wide by the admission lease so concurrent
        // submissions on any node cannot all admit against the same snapshot. The lease covers
        // only evaluate-then-create: once the record exists it is counted by every node, so the
        // progress row, queueing, and backend submission run after the lease is released.
        // The shared coordinator throws ExecutionAdmissionLeaseException; this boundary keeps the
        // public submit path on GeoprocessingAdmissionException.
        ExecutionJobRecord jobRecord;
        try
        {
            await using (var admissionWindow = await _dispatcher.EnterAdmissionWindowAsync(cancellationToken).ConfigureAwait(false))
            {
                // Records are only created inside this window, so a keyed replay whose first attempt
                // (on any node) won the race is resolved here — before admission charges the replay a
                // second rate slot or rejects it against its own original's active-job footprint.
                if (resolvedKey is not null)
                {
                    var existingInWindow = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
                    if (existingInWindow != null)
                    {
                        EnsureMatchingIdempotentRequest(
                            existingInWindow, requestFingerprint, ownerId, resolvedSecurityContext.TenantId, effectiveProtocolMetadata);
                        EnsureGPServerReplayBinding(existingInWindow, gpExecution, principal);
                        existingInWindow = await _dispatcher.RepairLocalDispatchAsync(existingInWindow, jobStore, cancellationToken, admissionWindowHeld: true)
                            .ConfigureAwait(false);
                        EnsureSubmissionDidNotRollback(existingInWindow);
                        GeoprocessingServiceLog.JobSubmittedIdempotent(_logger, jobId);
                        return existingInWindow;
                    }
                }

                ExecutionAdmissionDecision? admission;
                if (rasterGpuEscalated && isGpuJob && rasterGpuOptions.FallbackToNativeWhenGpuBusy)
                {
                    try
                    {
                        admission = await _dispatcher.EnsureAdmittedAsync(
                            ownerId, partitionKey, costWeight, priority, cancellationToken, isGpuJob: true).ConfigureAwait(false);
                    }
                    catch (GeoprocessingAdmissionException ex) when (IsGpuConcurrencyDenial(ex))
                    {
                        if (await FindUnservedNativeProcessAsync(plan, processCatalog, cancellationToken).ConfigureAwait(false) is not null)
                        {
                            throw;
                        }

                        var fallbackRouting = RasterGpuRoutingPolicy.Evaluate(
                            plan,
                            rasterGpuOptions,
                            IsGpuRasterEntitled(),
                            gpuSlotAvailable: false,
                            protocolMetadata,
                            isAdminOverride);
                        requiredRuntimeProfile = fallbackRouting.SelectedRuntime;
                        specParams[RasterGpuRoutingPolicy.RoutingRuntimeParameterKey] = fallbackRouting.SelectedRuntime;
                        specParams[RasterGpuRoutingPolicy.RoutingReasonParameterKey] = fallbackRouting.RoutingReason;
                        GpuTelemetry.RecordFallbackToCpu(
                            rasterTargetStep?.ProcessId ?? "unknown",
                            fallbackRouting.RoutingReason);
                        resourceProfile = cpuFallbackProfile;
                        costWeight = cpuFallbackCostWeight;
                        isGpuJob = false;
                        pendingRasterGpuOwnerScope = null;
                        pendingRasterGpuParams = null;
                        pendingRasterGpuWorkload = null;
                        workload = await _dispatcher.ResolveWorkloadAsync(
                            isCustomCode: false,
                            requiredRuntimeProfile,
                            cancellationToken,
                            resolvedKey is null ? null : ConfirmKeyedReplayAsync).ConfigureAwait(false);
                        admission = await _dispatcher.EnsureAdmittedAsync(
                            ownerId, partitionKey, costWeight, priority, cancellationToken, isGpuJob: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    admission = await _dispatcher.EnsureAdmittedAsync(
                        ownerId, partitionKey, costWeight, priority, cancellationToken, isGpuJob: isGpuJob).ConfigureAwait(false);
                }

                if (rasterGpuEscalated && isGpuJob && pendingRasterGpuOwnerScope is not null && pendingRasterGpuParams is not null)
                {
                    ownerScope = pendingRasterGpuOwnerScope;
                    workload = pendingRasterGpuWorkload;
                    foreach (var pair in pendingRasterGpuParams)
                    {
                        specParams[pair.Key] = pair.Value;
                    }
                }

                if (admission != null)
                {
                    specParams[ExecutionAdmissionEvaluator.CostWeightParameterKey] =
                        costWeight.ToString("R", CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(partitionKey))
                    {
                        specParams[ExecutionAdmissionEvaluator.PartitionKeyParameterKey] = partitionKey;
                    }
                }

                // A custom-code job forces the custom-code runtime profile so the claim
                // fence routes it to the custom-code Batch workload (and away from the lean
                // dispatcher and the GDAL worker); otherwise stamp the catalog-required profile.
                var spec = BuildSpec(
                    plan, specParams, requestMetadataKeys, workload, requiredRuntimeProfile, resourceProfile);
                if (gpExecution is not null)
                {
                    spec = spec with
                    {
                        GPServerBinding = new GPServerJobBinding(
                            gpExecution.ServiceId, gpExecution.TaskName, gpExecution.ProcessId)
                    };
                }

                // Stamped inside the admission window: the next submission's rate window counts this
                // job from its creation time, so time spent before admission must not shorten it.
                var createdAt = DateTimeOffset.UtcNow;
                jobRecord = new ExecutionJobRecord
                {
                    OperationId = jobId,
                    Status = ExecutionJobStatus.Queued,
                    Priority = priority,
                    CreatedAt = createdAt,
                    UpdatedAt = createdAt,
                    CurrentPhase = "Queued",
                    // Carry the submitting request's correlation ID and trace context across the
                    // queue boundary so the worker's execution span links back to it.
                    Audit = ControlPlaneTelemetry.WithSubmissionTraceContext(new OperationAuditInfo
                    {
                        IdempotencyKey = resolvedKey,
                        RequestedBy = ownerId,
                        RequestFingerprint = requestFingerprint,
                        CustomCodeOwnerScope = ownerScope,
                        // Pin the submitter's row/field security identity. Submit time is the
                        // only moment the principal exists — the worker that later runs this job has no
                        // HttpContext — so without this capture the background read would resolve NO
                        // RLS predicate and an EMPTY field mask and hand a restricted caller
                        // unrestricted data through a job artifact. Persisted on the durable record, so
                        // it survives a restart and is available to whichever node dequeues the job.
                        SubmitterSecurityContext = resolvedSecurityContext
                    }, Activity.Current),
                    Spec = spec,
                    // The workload's supported timeout policy must be durable on the job
                    // record. Workers and reconciliation then share the same deadline after
                    // claiming, restart, or a serving-node handoff.
                    TimeoutPolicy = GpResourceProfile.ResolveTimeoutPolicy(spec.Parameters),
                    // The provider runs a brokered harness job once per submission, so the attempt
                    // limit is enforced only by the retry policy on the job record.
                    RetryPolicy = ownerScope is not null && RuntimeProfiles.UsesBrokeredLane(spec.RuntimeProfile)
                        ? GpResourceProfile.ResolveRetryPolicy(spec.Parameters)
                        : null,
                    AdmissionRatePrincipal = admission is null
                        ? null
                        : ExecutionAdmissionIdentity.ResolveRatePrincipal(ownerId, partitionKey)
                };

                // A lease that expired while this node was paused may already be held by another
                // node admitting against the same snapshot: confirm (and extend) it right before the
                // record becomes visible, or reject without creating anything.
                await admissionWindow.EnsureHeldAsync().ConfigureAwait(false);

                var created = await jobStore.TryCreateAsync(jobRecord, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!created)
                {
                    var existing = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
                    if (existing != null)
                    {
                        EnsureMatchingIdempotentRequest(
                            existing, requestFingerprint, ownerId, resolvedSecurityContext.TenantId, effectiveProtocolMetadata);
                        EnsureGPServerReplayBinding(existing, gpExecution, principal);
                        existing = await _dispatcher.RepairLocalDispatchAsync(existing, jobStore, cancellationToken, admissionWindowHeld: true)
                            .ConfigureAwait(false);
                        EnsureSubmissionDidNotRollback(existing);
                        GeoprocessingServiceLog.JobSubmittedIdempotent(_logger, jobId);
                        return existing;
                    }

                    throw new InvalidOperationException("Failed to create or locate execution job.");
                }
            }
        }
        catch (ExecutionAdmissionLeaseException exception)
        {
            throw new GeoprocessingAdmissionException(
                exception.Outcome,
                exception.DenyingDimension,
                exception.PolicyRef,
                exception.Message,
                exception.RetryAfterSeconds);
        }

        try
        {
            // Re-read the persisted record so subsequent CAS writes (local dispatch or remote
            // backend preparation) carry the store-assigned Version (e.g. Version=1 in Postgres).
            jobRecord = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false) ?? jobRecord;

            var progress = GeoprocessingProgress.CreateForSubmittedJob(jobId, plan.PlanId);
            await _progressStore.SetProgressAsync(jobId, progress, ProgressRetention, cancellationToken)
                .ConfigureAwait(false);

            jobRecord = await _dispatcher.MaybeEnqueueLocalAsync(jobRecord, jobStore, cancellationToken)
                .ConfigureAwait(false);

            jobRecord = await _dispatcher.TrySubmitToBackendAsync(jobRecord, jobStore, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested
            || string.Equals(jobRecord.Spec.Backend, LocalBatchComputeBackend.BackendId, StringComparison.Ordinal))
        {
            await _customCodeGate.TryRevokeTokenAsync(mintedCustomCodeToken).ConfigureAwait(false);

            // The rollback's terminal transition removes the record from the active set, which
            // is what releases its concurrency and cost charge on every node.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ExecutionJobSubmissionHelper.TryRollbackCreatedJobAsync(
                jobStore,
                jobId,
                progressStore: _progressStore,
                progressRetention: ProgressRetention,
                failureMessage: "Submission failed.",
                logger: _logger,
                cancellationToken: cleanup.Token).ConfigureAwait(false);

            throw;
        }

        GeoprocessingServiceLog.JobSubmitted(_logger, jobId, plan.PlanId);

        return jobRecord;
    }

    public async Task<ExecutionJobRecord> GetJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        await _authorizer.EnsureAuthorizedAsync(
            principal,
            OperatorResourceType.Job,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        return await GetJobForTerminalAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
    }

    public ClaimsPrincipal CaptureOrphanCleanupPrincipal(string jobId, ClaimsPrincipal principal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentNullException.ThrowIfNull(principal);

        return new OrphanCleanupPrincipal(jobId, principal, _authorizer.CaptureReadScope(principal, _rbacOptions));
    }

    private sealed class OrphanCleanupPrincipal(
        string jobId,
        ClaimsPrincipal principal,
        TenantReadScope readScope) : ClaimsPrincipal(principal.Identities.Select(identity => new ClaimsIdentity(identity)))
    {
        internal string JobId { get; } = jobId;
        internal TenantReadScope ReadScope { get; } = readScope;
    }

    public async Task<ExecutionJobRecord> GetJobForTerminalAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new GeoprocessingValidationException("Job identifier is required.");
        }

        var jobStore = RequireJobStore();
        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
        }

        EnsureJobOwnership(job, principal);

        GeoprocessingServiceLog.JobRetrieved(_logger, jobId, job.Status.ToString());
        return job;
    }

    public async Task<GeoprocessingJobListPage> ListJobsAsync(
        GeoprocessingJobListFilter filter,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(principal);

        await _authorizer.EnsureAuthorizedAsync(
            principal,
            OperatorResourceType.Job,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        var jobStore = RequireJobStore();

        // Scope the store query to the caller for a non-admin so paging
        // is not under-filled. Without this the store returns a page of up-to-`limit` jobs
        // across ALL owners and the ownership post-filter below drops the ones the caller
        // cannot read — so a caller whose jobs are outnumbered by others' could receive a
        // near-empty page even though they own many jobs. Admins are not scoped (they see
        // all). The per-job ownership post-filter is retained as defense in depth.
        var administrator = JobOwnershipSecurity.IsAdministrator(principal);
        var ownerScope = administrator ? null : ResolvePrincipalId(principal);
        if (!administrator && ownerScope is null)
        {
            return new GeoprocessingJobListPage { Items = [] };
        }

        // Page the canonical store (newest first, status-filtered there), then apply
        // the adapter binding constraint and per-job ownership in the shared service so
        // no protocol surface can list jobs the caller cannot read. The store cursor is
        // tenant-scoped before pagination so the returned cursor cannot expose a foreign
        // job identifier. The cursor lets the client walk history without dupes; a page
        // may carry fewer than `limit` items after post-filtering.
        var tenantScope = _authorizer.CaptureReadScope(principal, _rbacOptions);
        var page = await jobStore.QueryAsync(
            CreateJobListQuery(filter, ownerScope, tenantScope),
            cancellationToken).ConfigureAwait(false);

        var items = page.Items
            .Where(job => MatchesRequiredParameters(job, filter.RequiredParameters) && IsJobReadable(job, principal))
            .ToList();

        GeoprocessingServiceLog.JobsListed(_logger, items.Count);
        return new GeoprocessingJobListPage
        {
            Items = items,
            NextCursor = page.NextCursor
        };
    }

    private const int MaxJobListPageSize = 200;

    private static bool MatchesRequiredParameters(
        ExecutionJobRecord job,
        IReadOnlyDictionary<string, string> required)
    {
        foreach (var (key, value) in required)
        {
            if (!job.Spec.Parameters.TryGetValue(key, out var actual) ||
                !string.Equals(actual, value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsJobReadable(ExecutionJobRecord job, ClaimsPrincipal principal)
        => principal is OrphanCleanupPrincipal cleanup
            ? string.Equals(job.OperationId, cleanup.JobId, StringComparison.Ordinal)
                && JobOwnershipSecurity.CanAccess(job.Audit, cleanup.ReadScope, cleanup)
            : _authorizer.CanReadJob(job.Audit, principal, _rbacOptions);

    public async Task<AnalysisResultPackage> GetJobResultsAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        await _authorizer.EnsureAuthorizedAsync(
            principal,
            OperatorResourceType.Job,
            OperatorOperation.Read,
            cancellationToken).ConfigureAwait(false);

        return await GetJobResultsForTerminalAsync(jobId, principal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AnalysisResultPackage> GetJobResultsForTerminalAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new GeoprocessingValidationException("Job identifier is required.");
        }

        var jobStore = RequireJobStore();
        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
        }

        EnsureJobOwnership(job, principal);

        if (!job.Status.IsTerminal())
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' has not reached a terminal state (current: {job.Status}).");
        }

        await _artifacts.ReplayTerminalCallbacksAsync(job).ConfigureAwait(false);
        var refreshed = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (refreshed == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
        }

        if (!refreshed.Status.IsTerminal())
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' has not reached a terminal state (current: {refreshed.Status}).");
        }

        return await _artifacts.GetOrSynthesizeResultPackageAsync(refreshed, cancellationToken).ConfigureAwait(false);
    }

    public Task CancelJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, principal, requireApproval: true, cancellationToken: cancellationToken);

    public Task CancelAbandonedJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, principal, requireApproval: false, cancellationToken: cancellationToken);

    private async Task CancelJobCoreAsync(
        string jobId,
        ClaimsPrincipal principal,
        bool requireApproval,
        string? gpServiceId = null,
        string? gpTaskName = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new GeoprocessingValidationException("Job identifier is required.");
        }

        var gpJob = gpServiceId is null ? null
            : await GetGPServerJobAsync(jobId, gpServiceId, gpTaskName, principal, cancellationToken).ConfigureAwait(false);
        var hasGPGrant = gpJob is not null && HasGPServerJobGrant(gpJob, gpServiceId!, gpTaskName, principal);
        if (!hasGPGrant)
        {
            await _authorizer.EnsureAuthorizedAsync(
                principal, OperatorResourceType.Job, OperatorOperation.Execute, cancellationToken).ConfigureAwait(false);
        }

        var jobStore = RequireJobStore();
        var job = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException($"Job '{jobId}' not found.");
        }

        EnsureJobOwnership(job, principal);
        if (hasGPGrant && !HasGPServerJobGrant(job, gpServiceId!, gpTaskName, principal))
        {
            throw new GeoprocessingNotFoundException($"Job '{jobId}' no longer matches its authorized GPServer binding.");
        }


        if (job.Status == ExecutionJobStatus.Cancelled)
        {
            await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

            var staleProgress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
                jobId, cancellationToken).ConfigureAwait(false);
            if (staleProgress != null && staleProgress.Status != OperationStatus.Cancelled)
            {
                var reconciledProgress = staleProgress.WithCancellation(DateTimeOffset.UtcNow, "Cancelled");
                await _progressStore.SetProgressAsync(
                    jobId, reconciledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (job.Status.IsTerminal())
        {
            await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                _progressStore, job, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
            GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, job.Status.ToString());
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' is in terminal state '{job.Status}' and cannot be cancelled.");
        }

        // Interactive cancellation is destructive and requires approval. Cleanup of a
        // job abandoned by this same principal's bounded synchronous request is a
        // server-owned lifecycle action; authorization and ownership were still enforced
        // above, but requiring a new interactive approval would make cleanup impossible.
        if (requireApproval)
        {
            var approval = _authorizer.EvaluateApproval(
                principal,
                new OperatorAuthorizationRequest
                {
                    ResourceType = OperatorResourceType.Job,
                    Operation = OperatorOperation.Execute,
                    IsDestructive = true
                });

            if (approval.IsRequired)
            {
                GeoprocessingServiceLog.CancelRejectedApprovalRequired(_logger, approval.PolicyRef ?? "unknown");
                throw new GeoprocessingApprovalRequiredException(
                    approval.PolicyRef ?? "unknown",
                    "Job cancellation requires approval.");
            }
        }

        var workerOwnsTerminalState = _cancellationNotifiers.CancelAny(jobId);

        if (workerOwnsTerminalState)
        {
            GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
            return;
        }

        var latest = await jobStore.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (latest == null)
        {
            GeoprocessingServiceLog.JobNotFound(_logger, jobId);
            throw new GeoprocessingNotFoundException(
                $"Job '{jobId}' was not found on re-read and could not be cancelled.");
        }

        if (!latest.Status.IsTerminal())
        {
            var backendResult = await _dispatcher.TryCancelViaBackendAsync(latest, jobStore, cancellationToken).ConfigureAwait(false);
            switch (backendResult.Outcome)
            {
                case RemoteCancelOutcome.Delegated:
                    GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
                    return;
                case RemoteCancelOutcome.TerminalConflict:
                    var terminalStatus = backendResult.TerminalStatus ?? latest.Status;
                    GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, terminalStatus.ToString());
                    throw new GeoprocessingPreconditionFailedException(
                        $"Job '{jobId}' reached terminal state '{terminalStatus}' before cancellation could be applied.");
                case RemoteCancelOutcome.Missing:
                    GeoprocessingServiceLog.JobNotFound(_logger, jobId);
                    throw new GeoprocessingNotFoundException(
                        $"Job '{jobId}' was deleted during cancellation.");
                case RemoteCancelOutcome.Unconfirmed:
                    GeoprocessingServiceLog.RemoteCancelCasExhausted(_logger, jobId);
                    throw new GeoprocessingCancellationUnconfirmedException(
                        $"Job '{jobId}' remote cancellation could not be confirmed after retries.");
                case RemoteCancelOutcome.Unsupported:
                    GeoprocessingServiceLog.RemoteCancelUnavailable(_logger, jobId, latest.Spec.Backend);
                    throw new GeoprocessingCancellationUnsupportedException(
                        $"Job '{jobId}' runs on backend '{latest.Spec.Backend}' which does not support cancellation.");
                case RemoteCancelOutcome.BackendNotFound:
                    GeoprocessingServiceLog.RemoteCancelUnavailable(_logger, jobId, latest.Spec.Backend);
                    throw new GeoprocessingCancellationUnsupportedException(
                        $"Job '{jobId}' runs on backend '{latest.Spec.Backend}' which is not registered.");
                case RemoteCancelOutcome.NotRemote:
                    break;
            }
        }

        if (latest.Status.IsTerminal())
        {
            if (latest.Status == ExecutionJobStatus.Cancelled)
            {
                await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

                var staleProgress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
                    jobId, cancellationToken).ConfigureAwait(false);
                if (staleProgress != null && staleProgress.Status != OperationStatus.Cancelled)
                {
                    var reconciledProgress = staleProgress.WithCancellation(DateTimeOffset.UtcNow, "Cancelled");
                    await _progressStore.SetProgressAsync(
                        jobId, reconciledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                _progressStore, latest, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
            GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, latest.Status.ToString());
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' is in terminal state '{latest.Status}' and cannot be cancelled.");
        }

        var cancelOutcome = await ExecutionJobCancellationHelper.TryApplyAsync(
            jobStore,
            jobId,
            latest,
            "Cancelled",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        switch (cancelOutcome.State)
        {
            case ExecutionJobCancellationState.CancellationRequested:
                GeoprocessingServiceLog.JobCancellationDelegated(_logger, jobId);
                return;
            case ExecutionJobCancellationState.TerminalConflict:
                await ExecutionJobSubmissionHelper.BridgeTerminalSubmissionProgressAsync(
                    _progressStore, cancelOutcome.Job!, ProgressRetention, cancellationToken: cancellationToken).ConfigureAwait(false);
                GeoprocessingServiceLog.CancelRejectedTerminal(_logger, jobId, cancelOutcome.Job!.Status.ToString());
                throw new GeoprocessingPreconditionFailedException(
                    $"Job '{jobId}' reached terminal state '{cancelOutcome.Job.Status}' before cancellation could be applied.");
            case ExecutionJobCancellationState.Missing:
                GeoprocessingServiceLog.JobNotFound(_logger, jobId);
                throw new GeoprocessingNotFoundException(
                    $"Job '{jobId}' was deleted during cancellation.");
            case ExecutionJobCancellationState.Unconfirmed:
                throw new GeoprocessingCancellationUnconfirmedException(
                    $"Job '{jobId}' cancellation could not be confirmed after retries.");
            case ExecutionJobCancellationState.Cancelled:
                break;
            default:
                throw new InvalidOperationException($"Unexpected durable cancellation outcome '{cancelOutcome.State}'.");
        }

        var now = DateTimeOffset.UtcNow;

        await _dispatcher.TryRemoveFromQueueAsync(jobId, cancellationToken).ConfigureAwait(false);

        var progress = await _progressStore.GetProgressAsync<GeoprocessingProgress>(
            jobId, cancellationToken).ConfigureAwait(false);
        if (progress != null)
        {
            var cancelledProgress = progress.WithCancellation(now, "Cancelled");
            await _progressStore.SetProgressAsync(
                jobId, cancelledProgress, ProgressRetention, cancellationToken).ConfigureAwait(false);
        }

        GeoprocessingServiceLog.JobCancelled(_logger, jobId);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    // A job the caller does not own is reported as not found so probing cannot confirm the identifier exists.
    private void EnsureJobOwnership(ExecutionJobRecord job, ClaimsPrincipal principal)
    {
        if (IsJobReadable(job, principal))
        {
            return;
        }

        GeoprocessingServiceLog.JobOwnershipDenied(_logger, job.OperationId);
        throw new GeoprocessingNotFoundException($"Job '{job.OperationId}' not found.");
    }

    private static string? ResolvePrincipalId(ClaimsPrincipal principal)
        => JobOwnershipSecurity.ResolveOwner(principal);

    private async Task EnsureApprovedAsync(
        ClaimsPrincipal principal,
        AnalysisPlan plan,
        string? idempotencyKey,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        bool isCustomCode,
        JobSecurityContext submitterSecurityContext,
        IProcessCatalog processCatalog,
        GPServerExecutionContext? gpExecution,
        CancellationToken cancellationToken)
    {
        var approvalGatedProcessId = ProcessDestructiveClassifier.FindFirstApprovalGatedProcessId(
            plan,
            processCatalog);
        if (approvalGatedProcessId != null)
        {
            GeoprocessingServiceLog.DestructivePlanDetected(_logger, plan.PlanId ?? "", approvalGatedProcessId);
        }

        var approval = AgentPrincipal.IsAgent(principal)
            ? ApprovalRequirement.Required(AgentPlanExecutionPolicyRef, "agent-change-requires-human-approval")
            : _authorizer.EvaluateApproval(
                principal,
                new OperatorAuthorizationRequest
                {
                    ResourceType = OperatorResourceType.Process,
                    Operation = OperatorOperation.Execute,
                    IsDestructive = approvalGatedProcessId != null
                });

        if (!approval.IsRequired)
        {
            return;
        }

        var policyRef = approval.PolicyRef ?? "unknown";
        GeoprocessingServiceLog.SubmitRejectedApprovalRequired(_logger, policyRef);

        if (gpExecution?.IsGranted(principal) == true)
        {
            // A permission snapshot is not a live API-key grant. Do not park a proposal
            // that cannot safely revalidate this scoped authority when approved later.
            throw new GeoprocessingApprovalRequiredException(policyRef,
                "Scoped GPServer execution grants do not support deferred approval. "
                + "Use an operator-authorized approval workflow; no proposal or job was created.");
        }

        // Park the gated plan on the approval lane. The dispatcher owns the durable
        // proposal/gateway surface (ADR-0064): when it is available and the
        // submission is not custom code it persists an AwaitingApproval proposal so the
        // plan is resumable via honua://proposals/{id}, then throws carrying the proposal
        // id; otherwise (custom code, or no gateway on lightweight hosts) it
        // hard-fails without a proposal id. This call always throws.
        await _dispatcher.CreateApprovalProposalOrThrowAsync(
                policyRef,
                plan,
                idempotencyKey,
                submitterSecurityContext.PrincipalId,
                protocolMetadata,
                isCustomCode,
                approvalGatedProcessId,
                submitterSecurityContext,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ExecutionJobRecord> ResumeApprovedJobAsync(
        GeoprocessExecutionPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(payload.Plan);

        // The approval gate was satisfied when the proposal was created; re-run the
        // submission with only that gate bypassed, attributing the job to the original
        // submitter recorded in the payload. A synthetic principal carrying
        // only the submitter identity preserves job ownership and partition-scoped
        // admission without re-deriving the submitter's roles. The baseline execute and
        // resource gates (mutating tier, per-layer read) are NOT bypassed —
        // SubmitJobCoreAsync re-runs them against the payload's revalidated submitter
        // snapshot, so a grant revoked while the proposal waited denies the resume.
        ApprovedProcessDefaults.Verify(payload.Plan, _processCatalog, payload.Metadata);
        var principal = BuildResumePrincipal(payload.RequestedBy);
        return await SubmitJobCoreAsync(
                payload.Plan,
                payload.IdempotencyKey,
                principal,
                payload.Metadata,
                resumingApproved: true,
                // Restore the ORIGINAL submitter's row/field security identity from the
                // proposal. The reconstructed resume principal carries only the
                // submitter's name, so re-capturing from it would pin an empty role set,
                // match zero RLS policies, and hand back an UNRESTRICTED read. Marked
                // inherited so a proposal persisted before the snapshot existed is REFUSED
                // rather than silently recaptured from that name-only principal.
                // A snapshot whose seal does not verify for this proposal is treated as missing.
                submitterSecurityContext: _dispatcher.VerifiedProposalSubmitter(payload),
                inheritsSubmitterSecurityContext: true,
                processCatalog: _processCatalog,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static ClaimsPrincipal BuildResumePrincipal(string? requestedBy)
    {
        var claims = new List<Claim>();
        if (!string.IsNullOrWhiteSpace(requestedBy))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, requestedBy));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "GeoprocessingApprovalResume"));
    }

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

    private IExecutionJobStore RequireJobStore()
        => _jobStore ?? throw GeoprocessingStoreUnavailableException.ForCause(
            _substrateOptions.Classify(jobStorePresent: false, jobQueuePresent: false));

    internal static string CreateJobId(string? idempotencyKey, string? ownerId = null, string? tenantId = null)
        => JobOwnershipSecurity.CreateJobId("gp", idempotencyKey, ownerId, tenantId);

    internal static string CreateRequestFingerprint(AnalysisPlan plan)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("planId", plan.PlanId);
            writer.WriteString("intentId", plan.IntentId);

            writer.WriteStartArray("steps");
            foreach (var step in plan.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("stepId", step.StepId);
                writer.WriteString("kind", step.Kind.ToString());
                writer.WriteString("processId", step.ProcessId ?? "");

                writer.WriteStartArray("inputs");
                foreach (var kv in step.Inputs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject();
                    writer.WriteString("Key", kv.Key);
                    writer.WriteString("Value", kv.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                // Preserve the pre-raster fingerprint byte shape for legacy plans. This is a
                // rolling-deployment contract: jobs submitted before typed raster bindings existed
                // omitted the property, so emitting an empty array would make a retry conflict with
                // its already-durable idempotency record.
                if (step.RasterSources.Count > 0)
                {
                    writer.WriteStartArray("rasterSources");
                    foreach (var source in step.RasterSources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("Key", source.Key);
                        writer.WriteString("Descriptor", RasterSourceJson.Serialize(source.Value));
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                writer.WriteStartArray("dependsOn");
                foreach (var d in step.DependsOn.OrderBy(d => d, StringComparer.Ordinal))
                {
                    writer.WriteStringValue(d);
                }
                writer.WriteEndArray();

                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("outputs");
            foreach (var o in plan.Outputs.Select(o => o.ToString()).OrderBy(o => o, StringComparer.Ordinal))
            {
                writer.WriteStringValue(o);
            }
            writer.WriteEndArray();

            // Workspace, overwrite, output CRS, and OGC output selection are compared from
            // the durable spec in EnsureMatchingIdempotentRequest. They are not written here:
            // an empty object would change this rolling-deployment byte shape and make a retry
            // of an already-stored plan with no protocol controls conflict with itself.
            writer.WriteEndObject();
        }

        // Hash the MemoryStream's internal buffer directly via the span overload instead
        // of buffer.ToArray(), which would copy the whole written payload just to hand it
        // to SHA256.HashData.
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))).ToLowerInvariant();
    }

    private static void EnsureGPServerReplayBinding(
        ExecutionJobRecord existing, GPServerExecutionContext? execution, ClaimsPrincipal principal)
    {
        if (execution?.IsGranted(principal) == true
            && (!HasGPServerJobGrant(existing, execution.ServiceId, execution.TaskName, principal)
                || !string.Equals(existing.Spec.GPServerBinding?.ProcessId, execution.ProcessId, StringComparison.Ordinal)))
        {
            // Check before redispatch as well as before returning: same-owner/same-plan
            // fingerprints do not establish a GP binding for legacy or other-protocol jobs.
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }
    }

    private static void EnsureMatchingIdempotentRequest(
        ExecutionJobRecord existing,
        string requestFingerprint,
        string? ownerId,
        string? tenantId,
        IReadOnlyDictionary<string, string>? protocolMetadata)
        => EnsureMatchingIdempotentRequest(
            existing,
            requestFingerprint,
            JobOwnershipSecurity.MatchesSubmitter(existing.Audit, ownerId, tenantId),
            protocolMetadata);

    private static void EnsureMatchingIdempotentRequest(
        ExecutionJobRecord existing,
        string requestFingerprint,
        bool ownedByCaller,
        IReadOnlyDictionary<string, string>? protocolMetadata)
    {
        // Reject cross-principal replay: a different caller must not silently
        // receive another principal's job via an idempotency-key collision.
        if (!ownedByCaller)
        {
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }

        var existingFingerprint = existing.Audit.RequestFingerprint;
        if (string.IsNullOrWhiteSpace(existingFingerprint)
            || !string.Equals(existingFingerprint, requestFingerprint, StringComparison.Ordinal)
            || !ProtocolControlsMatch(existing.Spec.Parameters, protocolMetadata))
        {
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }
    }

    private static IReadOnlyDictionary<string, string>? ResolveEffectiveProtocolControls(
        IReadOnlyDictionary<string, string>? requested,
        ExecutionJobDefinition? workload)
    {
        if (workload is null)
        {
            return requested;
        }

        var effective = requested is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(requested);
        foreach (var entry in workload.Parameters)
        {
            // These controls are adapter inputs, never server-stamped plan or admission keys.
            // BuildSpec gives a declared workload value precedence whether requested or omitted.
            if (IsProtocolControl(entry.Key))
            {
                effective[entry.Key] = entry.Value;
            }
        }

        return effective;
    }

    private const string ReleaseControlDefaultPrefix = "honua.release.workload_control.";

    private static bool IsProtocolControl(string key)
        => key is GeoprocessingProtocolMetadataKeys.GPServerWorkspace
            or GeoprocessingProtocolMetadataKeys.GPServerOverwriteOutput
            or GeoprocessingProtocolMetadataKeys.GPServerOutSr
            || IsOutputSelectionKey(key);

    private static bool ProtocolControlsMatch(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        if (stored.ContainsKey(GpProcessReleaseAdmission.ReleaseLockDigestParam))
        {
            var effective = requested is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(requested);
            foreach (var entry in stored)
            {
                if (entry.Key.StartsWith(ReleaseControlDefaultPrefix, StringComparison.Ordinal))
                {
                    effective[entry.Key[ReleaseControlDefaultPrefix.Length..]] = entry.Value;
                }
            }

            requested = effective;
        }

        return ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerWorkspace)
            && ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerOverwriteOutput)
            && ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerOutSr)
            && ScalarControlMatches(stored, requested, GpProcessReleaseAdmission.ProcessParam)
            && ReleaseInputsMatch(stored, requested)
            && OutputSelectionMatches(stored, requested);
    }

    private static bool ReleaseInputsMatch(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        if (requested is null || !requested.ContainsKey(GpProcessReleaseAdmission.ProcessParam))
        {
            return true;
        }

        // Compare explicit code and input values with the admitted spec, never the
        // current binding. Omitted release-derived values remain valid on replay.
        foreach (var pair in requested)
        {
            if (pair.Key.StartsWith("customcode.", StringComparison.Ordinal)
                && (!stored.TryGetValue(pair.Key, out var value)
                    || !string.Equals(value, pair.Value?.Trim(), StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ScalarControlMatches(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested,
        string key)
    {
        var storedPresent = stored.TryGetValue(key, out var storedValue);
        string? requestedValue = null;
        var requestedPresent = requested is not null && requested.TryGetValue(key, out requestedValue);
        return storedPresent == requestedPresent
            && (!storedPresent || string.Equals(storedValue, requestedValue, StringComparison.Ordinal));
    }

    private static bool OutputSelectionMatches(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        var requestedCount = 0;
        if (requested is not null)
        {
            foreach (var entry in requested)
            {
                if (!IsOutputSelectionKey(entry.Key))
                {
                    continue;
                }

                requestedCount++;
                if (!stored.TryGetValue(entry.Key, out var storedValue)
                    || !string.Equals(storedValue, entry.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        var storedCount = 0;
        foreach (var entry in stored)
        {
            if (IsOutputSelectionKey(entry.Key))
            {
                storedCount++;
            }
        }

        return storedCount == requestedCount;
    }

    private static bool IsOutputSelectionKey(string key)
    {
        if (!key.StartsWith(GeoprocessingProtocolMetadataKeys.OutputNamePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var index = key.AsSpan(GeoprocessingProtocolMetadataKeys.OutputNamePrefix.Length);
        return !index.IsEmpty && !index.ContainsAnyExceptInRange('0', '9');
    }

    private static void EnsureSubmissionDidNotRollback(ExecutionJobRecord existing)
    {
        if (ExecutionJobSubmissionHelper.IsSubmissionRollback(existing))
        {
            throw new GeoprocessingIdempotencyConflictException(
                existing.OperationId,
                $"Job '{existing.OperationId}' submission previously failed before queueing. Retry with a new idempotency key.");
        }
    }
}
