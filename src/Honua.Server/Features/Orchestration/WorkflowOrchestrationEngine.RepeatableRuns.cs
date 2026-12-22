// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Orchestration;

internal sealed record WorkflowRunRequest(
    string RunId,
    WorkflowTriggerKind TriggerKind,
    ClaimsPrincipal Principal,
    IReadOnlyDictionary<string, string>? Metadata)
{
    // Set when the caller cannot be recognised, so nothing proves that a stored run answers this request.
    public bool RefusesStoredRun { get; init; }
}

internal sealed partial class WorkflowOrchestrationEngine
{
    // The run id names the request, so a repeated request returns the run the first one stored.
    internal async Task<WorkflowRun> CreateRunOnceAsync(
        WorkflowDefinition definition,
        WorkflowRunRequest request,
        CancellationToken cancellationToken)
        => await _runStore.GetAsync(request.RunId, cancellationToken).ConfigureAwait(false)
            ?? await CreateRunAsync(definition, request, cancellationToken).ConfigureAwait(false);

    // The key belongs to one caller. Sending it again with another workflow or other metadata is refused.
    internal async Task<WorkflowRun> CreateManualRunAsync(
        WorkflowDefinition definition,
        ManualWorkflowRunRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return await CreateRunAsync(
                definition, WorkflowTriggerKind.Manual, request.Principal, request.Metadata, cancellationToken).ConfigureAwait(false);
        }

        var tenantContext = _httpContextAccessor?.HttpContext?.RequestServices.GetService<ITenantContext>();
        var tenantId = JobSecurityContextCapture.Capture(request.Principal, _rbacOptions, tenantContext).TenantId;
        var owner = JobOwnershipSecurity.ResolveOwner(request.Principal);
        var runId = JobOwnershipSecurity.CreateJobId("wf", request.IdempotencyKey, owner, tenantId);
        var runRequest = new WorkflowRunRequest(runId, WorkflowTriggerKind.Manual, request.Principal, request.Metadata)
        {
            RefusesStoredRun = owner is null,
        };
        var run = owner is null
            ? await CreateRunAsync(definition, runRequest, cancellationToken).ConfigureAwait(false)
            : await CreateRunOnceAsync(definition, runRequest, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(run.WorkflowId, definition.WorkflowId, StringComparison.Ordinal)
            || !HasMetadata(run, request.Metadata))
        {
            throw new GeoprocessingIdempotencyConflictException();
        }

        return run;
    }

    private static bool HasMetadata(WorkflowRun run, IReadOnlyDictionary<string, string> requested)
        => run.Metadata.Count == requested.Count
            && requested.All(entry => run.Metadata.TryGetValue(entry.Key, out var stored)
                && string.Equals(stored, entry.Value, StringComparison.Ordinal));
}

internal sealed record ManualWorkflowRunRequest(
    string? IdempotencyKey,
    ClaimsPrincipal Principal,
    IReadOnlyDictionary<string, string> Metadata);
