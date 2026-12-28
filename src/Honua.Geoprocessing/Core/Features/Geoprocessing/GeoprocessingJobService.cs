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
}
