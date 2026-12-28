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
}
