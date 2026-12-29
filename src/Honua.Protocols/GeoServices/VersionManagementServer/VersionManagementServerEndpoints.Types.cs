// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private readonly record struct RouteVersionCall(string ServiceId, string VersionGuid, HttpContext Context);

    private readonly record struct ContextToken(HttpContext Context, CancellationToken CancellationToken);

    private readonly record struct SessionCall
    {
        public required HttpContext Context { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public IReadOnlyDictionary<string, StringValues>? Values { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private readonly record struct ReadSessionCall
    {
        public required string ServiceId { get; init; }
        public required string VersionGuid { get; init; }
        public required HttpContext Context { get; init; }
        public required IResourceValidator ResourceValidator { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public required VersionSessionAction Action { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private readonly record struct VersionOwnerCheck
    {
        public required HttpContext Context { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public required Guid VersionId { get; init; }
        public required string VersionGuidString { get; init; }
        public string? ServiceId { get; init; }
    }

    private readonly record struct VersionLookupScope(HttpContext Context, string? ServiceId);

    private readonly record struct DifferencesExecution(HttpContext Context, IVersionManager VersionManager, CancellationToken CancellationToken);

    private readonly record struct RestoreParseInput(Guid VersionId, string Owner, IReadOnlyDictionary<string, StringValues> Values);

    private readonly record struct RequestedResolution(VersionConflictResolution Resolution, int? ServiceLayerId);

    private readonly record struct ShownConflict(VersionReconcileConflict Conflict, int[] ServiceLayerIds);

    private readonly record struct IntBounds(int Default, int Min, int Max);

    private readonly record struct DifferencesGateResult
    {
        public MetadataV2Service? Service { get; init; }
        public Guid VersionId { get; init; }
        public IReadOnlyDictionary<string, StringValues>? Values { get; init; }
        public IResult? Error { get; init; }
    }

    private readonly record struct PurgeLockAuditRecord
    {
        public required string ServiceId { get; init; }
        public required string VersionGuid { get; init; }
        public required string Actor { get; init; }
        public string? LockOwnerFilter { get; init; }
        public required int PurgedCount { get; init; }
    }

    private readonly record struct CreateVersionArgs
    {
        public required string ServiceId { get; init; }
        public required string VersionName { get; init; }
        public required IReadOnlyDictionary<string, StringValues> Values { get; init; }
        public required IVersionManager VersionManager { get; init; }
    }

    private readonly record struct ReconcileExecution
    {
        public required IVersionManager VersionManager { get; init; }
        public required Guid VersionId { get; init; }
        public required VersionReconcilePolicy Policy { get; init; }
        public required VersionConflictDetection Detection { get; init; }
    }

    private readonly record struct JobStatusRoute
    {
        public required string ServiceId { get; init; }
        public required string VersionGuid { get; init; }
        public required string JobId { get; init; }
        public required HttpContext Context { get; init; }
        public required IResourceValidator ResourceValidator { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public required IVersionJobRunner JobRunner { get; init; }
    }

    private static VersionManagementServiceInfo BuildServiceInfo(HttpContext context)
    {
        var versionManager = context.RequestServices.GetService<IVersionManager>();
        return new VersionManagementServiceInfo
        {
            DefaultVersionGuid = ToWireGuid(DefaultVersionId),
            Capabilities = versionManager?.SupportsVersioning == true
                ? BuildSupportedCapabilities()
                : BuildUnsupportedCapabilities(),
        };
    }

    private static async Task<(Guid VersionId, string ResolvedName, IResult? Error)> ResolveDeleteByNameTargetAsync(
        (HttpContext Context, string CanonicalServiceId) scope,
        (IReadOnlyDictionary<string, StringValues> Values, IVersionManager VersionManager) deps,
        CancellationToken cancellationToken)
    {
        var versionName = GeoServicesRequestValueHelpers.GetValueString(deps.Values, "versionName")?.Trim();
        if (string.IsNullOrWhiteSpace(versionName) || versionName.StartsWith('.') || versionName.EndsWith('.'))
        {
            return (Guid.Empty, string.Empty,
                StandardErrorHelpers.CreateBadRequest(scope.Context, "versionName parameter is required and must identify a version."));
        }

        if (versionName.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)
            || versionName.Equals("sde.DEFAULT", StringComparison.OrdinalIgnoreCase))
        {
            return (Guid.Empty, string.Empty, StandardErrorHelpers.CreateConflict(scope.Context, "The DEFAULT version cannot be deleted."));
        }

        if (!versionName.Contains('.'))
        {
            var (owner, ownerError) = TryResolveOwner(scope.Context);
            if (ownerError is not null)
            {
                return (Guid.Empty, string.Empty, ownerError);
            }

            versionName = owner! + "." + versionName;
        }

        return await MatchVisibleVersionByNameAsync(scope, (versionName, deps.VersionManager), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<(Guid VersionId, string ResolvedName, IResult? Error)> MatchVisibleVersionByNameAsync(
        (HttpContext Context, string CanonicalServiceId) scope,
        (string VersionName, IVersionManager VersionManager) target,
        CancellationToken cancellationToken)
    {
        var callerName = VersionSessionOwner.ResolveCallerOwner(scope.Context);
        var isAdmin = ServiceDataEditorAuthorization.IsAdminPrincipal(scope.Context);
        var versions = await target.VersionManager.ListAsync(cancellationToken).ConfigureAwait(false);
        var matches = versions.Where(version =>
            IsVersionInService(version, scope.CanonicalServiceId)
            && ToWireVersionName(version).Equals(target.VersionName, StringComparison.OrdinalIgnoreCase)
            && VersionAccessPolicy.IsVersionVisible(version, callerName, isAdmin)).ToArray();
        if (matches.Length == 0)
        {
            return (Guid.Empty, string.Empty, StandardErrorHelpers.CreateNotFound(scope.Context, $"Version '{target.VersionName}' was not found."));
        }

        return matches.Length != 1
            ? (Guid.Empty, string.Empty, StandardErrorHelpers.CreateConflict(scope.Context, "versionName identifies more than one branch version."))
            : (matches[0].VersionId, target.VersionName, null);
    }

    private static async Task<(VersionJob? Job, IResult? Error)> ResolveAuthorizedJobAsync(
        JobStatusRoute route,
        string canonicalServiceId,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(route.VersionGuid, out var versionId))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(route.Context, "versionGuid is not a valid GUID."));
        }

        if (!Guid.TryParse(route.JobId, out var jobGuid))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(route.Context, "jobId is not a valid GUID."));
        }

        var job = await route.JobRunner.GetJobAsync(jobGuid, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return (null, StandardErrorHelpers.CreateNotFound(route.Context, $"Version job '{route.JobId}' was not found."));
        }

        var versionError = await ValidateJobVersionAccessAsync(route, canonicalServiceId, (versionId, job))
            .ConfigureAwait(false);
        return versionError is not null ? (null, versionError) : (job, null);
    }

    private static async Task<IResult?> ValidateJobVersionAccessAsync(
        JobStatusRoute route,
        string canonicalServiceId,
        (Guid VersionId, VersionJob Job) target)
    {
        if (!await IsJobOfServiceAsync(target.Job, canonicalServiceId, new ContextToken(route.Context, route.Context.RequestAborted)).ConfigureAwait(false)
            || target.Job.VersionId != target.VersionId
            || await FindVisibleVersionAsync(route.VersionManager, target.VersionId, new VersionLookupScope(route.Context, canonicalServiceId))
                .ConfigureAwait(false) is not { } jobVersion)
        {
            return StandardErrorHelpers.CreateNotFound(route.Context, $"Version job '{route.JobId}' was not found.");
        }

        if (jobVersion.Access is VersionAccess.Private or VersionAccess.Protected
            && !VersionAccessPolicy.CanManageVersion(jobVersion, VersionSessionOwner.ResolveCallerOwner(route.Context),
                ServiceDataEditorAuthorization.IsAdminPrincipal(route.Context)))
        {
            return StandardErrorHelpers.CreateForbidden(route.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        return null;
    }

    // A stored job can name its service by the text of the request that started it, so that text is resolved like a request path.
    private static async Task<bool> IsJobOfServiceAsync(VersionJob job, string serviceId, ContextToken call)
        => string.Equals(job.Service, serviceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                (await FindServiceAsync(job.Service, call).ConfigureAwait(false))?.Metadata.Id, serviceId, StringComparison.Ordinal);
}
