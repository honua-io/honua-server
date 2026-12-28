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
}
