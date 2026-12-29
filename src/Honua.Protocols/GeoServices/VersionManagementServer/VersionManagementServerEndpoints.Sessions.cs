// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private static async Task<IResult?> EnsureNoBlockingEditSessionAsync(
        Guid versionId,
        IVersionManager versionManager,
        ContextToken call)
    {
        var (caller, ownerError) = TryResolveOwner(call.Context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var sessions = await versionManager.GetActiveSessionsAsync(versionId, call.CancellationToken).ConfigureAwait(false);
        var blocker = sessions.FirstOrDefault(s =>
            s.Mode == VersionSessionMode.Edit
            && !string.Equals(s.Owner, caller, StringComparison.OrdinalIgnoreCase));
        if (blocker.SessionId != Guid.Empty)
        {
            return InProgress(call.Context, new VersionLockedException(versionId));
        }

        return null;
    }

    private static async Task<IResult> StartDurableSessionAsync(
        Guid versionId,
        VersionSessionMode mode,
        SessionCall call)
    {
        var (owner, ownerError) = TryResolveOwner(call.Context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var sessionId = ParseOptionalSessionId(call.Values);
        try
        {
            var session = await call.VersionManager.StartSessionAsync(new VersionSessionRequest
            {
                VersionId = versionId,
                Mode = mode,
                Owner = owner!,
                SessionId = sessionId,
            }, call.CancellationToken).ConfigureAwait(false);
            return MomentWithSession(session.Moment, session.SessionId);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(call.Context, ex);
        }
    }

    private static async Task<IResult> StopDurableSessionAsync(
        Guid versionId,
        VersionSessionMode mode,
        SessionCall call)
    {
        var (owner, ownerError) = TryResolveOwner(call.Context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var sessionId = ParseOptionalSessionId(call.Values);
        _ = await call.VersionManager.StopSessionAsync(new VersionStopSessionRequest
        {
            VersionId = versionId,
            Mode = mode,
            Owner = owner!,
            SessionId = sessionId,
        }, call.CancellationToken).ConfigureAwait(false);
        return Moment(true);
    }

    // The one lookup for a single version by id: null when the version is unknown or the caller may
    // not see it, so every reader (versions, sessions, jobs, lifecycle gates) answers a hidden
    // Private version exactly as it answers an unknown one.
    private static async Task<GdbVersion?> FindVisibleVersionAsync(
        IVersionManager versionManager,
        Guid versionId,
        VersionLookupScope scope)
    {
        var versions = await versionManager.ListAsync(scope.Context.RequestAborted).ConfigureAwait(false);
        var version = versions.FirstOrDefault(v => v.VersionId == versionId);
        var inService = scope.ServiceId is null || IsVersionInService(version, scope.ServiceId);
        var visible = version.VersionId == versionId &&
            inService &&
            VersionAccessPolicy.IsVersionVisible(version, VersionSessionOwner.ResolveCallerOwner(scope.Context),
                ServiceDataEditorAuthorization.IsAdminPrincipal(scope.Context));
        return visible ? version : null;
    }

    private static async Task<IResult> HandleEditSessionAsync(
        RouteVersionCall call,
        IVersionManager versionManager,
        (VersionSessionAction Action, CancellationToken CancellationToken) options)
    {
        var (gate, service, values) = await AuthorizeWriteAndReadAsync(call.ServiceId, call.Context, versionManager, options.CancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (!Guid.TryParse(call.VersionGuid, out var versionId))
        {
            return StandardErrorHelpers.CreateBadRequest(call.Context, "versionGuid is not a valid GUID.");
        }

        var version = await FindVisibleVersionAsync(versionManager, versionId, new VersionLookupScope(call.Context, service!.Metadata.Id))
            .ConfigureAwait(false);
        if (version is null)
        {
            return StandardErrorHelpers.CreateNotFound(call.Context, $"Version '{call.VersionGuid}' was not found.");
        }

        // Match the owner-or-admin lifecycle gate (trunk AcknowledgeSessionAsync / BH3-004):
        // edit sessions stay restricted to the version owner or a service admin even on Public versions.
        var canEdit = VersionAccessPolicy.CanManageVersion(version.Value, VersionSessionOwner.ResolveCallerOwner(call.Context),
            ServiceDataEditorAuthorization.IsAdminPrincipal(call.Context));
        if (!canEdit)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        var sessionCall = new SessionCall { Context = call.Context, VersionManager = versionManager, Values = values, CancellationToken = options.CancellationToken };
        return options.Action == VersionSessionAction.Start
            ? await StartDurableSessionAsync(versionId, VersionSessionMode.Edit, sessionCall).ConfigureAwait(false)
            : await StopDurableSessionAsync(versionId, VersionSessionMode.Edit, sessionCall).ConfigureAwait(false);
    }

    // A read session follows the read rule rather than the lifecycle rule, and a version the caller cannot see is 404 so its existence is not leaked.
    private static async Task<IResult> HandleReadSessionAsync(ReadSessionCall request)
    {
        var (gate, canonicalServiceId) = await ValidateReadSessionGateAsync(request).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (!Guid.TryParse(request.VersionGuid, out var versionId))
        {
            return StandardErrorHelpers.CreateBadRequest(request.Context, "versionGuid is not a valid GUID.");
        }

        if (versionId == DefaultVersionId)
        {
            return Moment(true);
        }

        if (await FindVisibleVersionAsync(request.VersionManager, versionId, new VersionLookupScope(request.Context, canonicalServiceId))
                .ConfigureAwait(false) is null)
        {
            return StandardErrorHelpers.CreateNotFound(request.Context, $"Version '{request.VersionGuid}' was not found.");
        }

        var (values, _) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(
            request.Context.Request, request.CancellationToken).ConfigureAwait(false);
        var sessionCall = new SessionCall
        {
            Context = request.Context,
            VersionManager = request.VersionManager,
            Values = values,
            CancellationToken = request.CancellationToken,
        };
        return request.Action == VersionSessionAction.Start
            ? await StartDurableSessionAsync(versionId, VersionSessionMode.Read, sessionCall).ConfigureAwait(false)
            : await StopDurableSessionAsync(versionId, VersionSessionMode.Read, sessionCall).ConfigureAwait(false);
    }

    private static async Task<(IResult? Error, string? CanonicalServiceId)> ValidateReadSessionGateAsync(ReadSessionCall request)
    {
        var validation = await ValidateReadableServiceAsync(
            request.ServiceId, request.Context, request.ResourceValidator, request.CancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return (validation.ErrorResult, null);
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            request.Context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return (entitlementGate, null);
        }

        return request.VersionManager.SupportsVersioning
            ? (null, validation.Service!.Metadata.Id)
            : (StandardErrorHelpers.CreateNotImplemented(
                request.Context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]), null);
    }
}
