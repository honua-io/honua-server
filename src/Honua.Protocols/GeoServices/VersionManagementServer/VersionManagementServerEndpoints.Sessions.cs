// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private static async Task<IResult?> EnsureNoBlockingEditSessionAsync(
        Guid versionId,
        IVersionManager versionManager,
        ContextToken call)
    {
        var sessions = await versionManager.GetActiveSessionsAsync(versionId, call.CancellationToken).ConfigureAwait(false);
        var caller = call.Context.User?.Identity?.Name;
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
            VersionAccessPolicy.IsVersionVisible(version, scope.Context.User?.Identity?.Name,
                ServiceDataEditorAuthorization.IsAdminPrincipal(scope.Context));
        return visible ? version : null;
    }

    private static async Task<IResult> HandleEditSessionAsync(
        RouteVersionCall call,
        IVersionManager versionManager,
        (VersionSessionAction Action, CancellationToken CancellationToken) options)
    {
        var (gate, values) = await AuthorizeAndReadAsync(call.ServiceId, call.Context, versionManager, options.CancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (!Guid.TryParse(call.VersionGuid, out var versionId))
        {
            return StandardErrorHelpers.CreateBadRequest(call.Context, "versionGuid is not a valid GUID.");
        }

        var version = await FindVisibleVersionAsync(versionManager, versionId, new VersionLookupScope(call.Context, call.ServiceId))
            .ConfigureAwait(false);
        if (version is null)
        {
            return StandardErrorHelpers.CreateNotFound(call.Context, $"Version '{call.VersionGuid}' was not found.");
        }

        var canEdit = VersionAccessPolicy.IsOpenToEveryEditor(version.Value)
            || VersionAccessPolicy.CanManageVersion(version.Value, call.Context.User?.Identity?.Name,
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
        var gate = await ValidateReadSessionGateAsync(request).ConfigureAwait(false);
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

        if (await FindVisibleVersionAsync(request.VersionManager, versionId, new VersionLookupScope(request.Context, request.ServiceId))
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

    private static async Task<IResult?> ValidateReadSessionGateAsync(ReadSessionCall request)
    {
        var problem = await ValidateServiceAsync(
            request.ServiceId, request.Context, request.ResourceValidator, request.CancellationToken)
            .ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            request.Context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        return request.VersionManager.SupportsVersioning
            ? null
            : StandardErrorHelpers.CreateNotImplemented(
                request.Context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]);
    }

    private static async Task<IResult?> RequireEditableUnmaskedLayersAsync(
        string serviceId,
        IReadOnlyList<VersionRowTarget> rows,
        ContextToken call)
    {
        var graphProvider = call.Context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        var snapshot = await graphProvider.GetCurrentAsync(call.CancellationToken).ConfigureAwait(false);
        var service = snapshot.Graph.Services.FirstOrDefault(s =>
            string.Equals(s.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.EffectivePublicName, serviceId, StringComparison.OrdinalIgnoreCase));
        if (service is null)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        var authorized = await ResolveAuthorizedServiceLayersAsync(
            service, snapshot, call.Context, AuthorizationOperation.Update, call.CancellationToken).ConfigureAwait(false);
        return await EnsureLayersEditableAndUnmaskedAsync(rows.Select(r => r.LayerId).Distinct(), authorized, call)
            .ConfigureAwait(false);
    }

    private static async Task<IResult?> EnsureLayersEditableAndUnmaskedAsync(
        IEnumerable<int> layerIds,
        Dictionary<int, MetadataV2Object> authorized,
        ContextToken call)
    {
        foreach (var layerId in layerIds)
        {
            if (!authorized.TryGetValue(layerId, out var resource))
            {
                return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
            }

            var withheld = await GeoServicesWithheldFields
                .WithheldFieldNamesAsync(call.Context, resource, call.CancellationToken).ConfigureAwait(false);
            if (withheld.Count > 0)
            {
                return StandardErrorHelpers.CreateForbidden(
                    call.Context, "Cannot restore rows on a layer with withheld fields.");
            }
        }

        return null;
    }

    private static async Task<VersionDifferenceItem[]> ScopeAndRedactDifferencesAsync(
        MetadataV2Service service,
        IReadOnlyList<VersionDifferenceFeature> differences,
        ContextToken call)
    {
        if (differences.Count == 0)
        {
            return [];
        }

        var graphProvider = call.Context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return [];
        }

        var snapshot = await graphProvider.GetCurrentAsync(call.CancellationToken).ConfigureAwait(false);
        var authorized = await ResolveAuthorizedServiceLayersAsync(
            service, snapshot, call.Context, AuthorizationOperation.Query, call.CancellationToken).ConfigureAwait(false);
        if (authorized.Count == 0)
        {
            return [];
        }

        return await ProjectDifferencesAsync(differences, authorized, call).ConfigureAwait(false);
    }

    private static async Task<VersionDifferenceItem[]> ProjectDifferencesAsync(
        IReadOnlyList<VersionDifferenceFeature> differences,
        Dictionary<int, MetadataV2Object> authorized,
        ContextToken call)
    {
        var withheldByLayer = new Dictionary<int, IReadOnlySet<string>>();
        var items = new List<VersionDifferenceItem>(differences.Count);
        foreach (var diff in differences)
        {
            if (!authorized.TryGetValue(diff.LayerId, out var resource))
            {
                continue;
            }

            if (!withheldByLayer.TryGetValue(diff.LayerId, out var withheld))
            {
                withheld = await GeoServicesWithheldFields
                    .WithheldFieldNamesAsync(call.Context, resource, call.CancellationToken).ConfigureAwait(false);
                withheldByLayer[diff.LayerId] = withheld;
            }

            items.Add(new VersionDifferenceItem
            {
                LayerId = diff.LayerId,
                ObjectId = diff.ObjectId,
                DifferenceType = DifferenceTypeToString(diff.DifferenceType),
                Geometry = diff.GeometryWkt,
                Attributes = StripWithheldJsonFields(diff.AttributesJson, withheld),
                BaseGeometry = diff.BaseGeometryWkt,
                BaseAttributes = StripWithheldJsonFields(diff.BaseAttributesJson, withheld),
                BranchGeneration = diff.BranchGeneration,
            });
        }

        return items.ToArray();
    }

    private static async Task RecordPurgeLockAuditAsync(PurgeLockAuditRecord record, ContextToken call)
    {
        var auditLog = call.Context.RequestServices.GetService<IAuditLog>();
        if (auditLog is null)
        {
            return;
        }

        var details = new JsonObject
        {
            ["serviceId"] = record.ServiceId,
            ["versionGuid"] = record.VersionGuid,
            ["purgedSessionCount"] = record.PurgedCount,
        };
        AuditEvent.AddDetailIfPresent(details, "lockOwnerFilter", record.LockOwnerFilter);
        var correlationId = call.Context.TraceIdentifier ?? Guid.NewGuid().ToString("N");
        await auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.AdminAction,
            Actor = record.Actor,
            ActorType = call.Context.User?.Identity?.IsAuthenticated == true ? AuditActorType.UserId : AuditActorType.Anonymous,
            ResourceType = "VersionLock",
            ResourceId = $"{record.ServiceId}/{record.VersionGuid}",
            Action = "versioning.purgeLock",
            Outcome = AuditOutcome.Success,
            CorrelationId = correlationId,
            RemoteIp = call.Context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = call.Context.Request.Headers.UserAgent.ToString(),
            Details = details.ToJsonString(),
        }, call.CancellationToken).ConfigureAwait(false);
    }

    private static (string? Owner, IResult? Error) TryResolveOwner(HttpContext context)
    {
        var name = context.User?.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return (name.Trim(), null);
        }

        if (context.User?.Identity?.IsAuthenticated == true)
        {
            var subject = context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? context.User.FindFirstValue("sub");
            if (!string.IsNullOrWhiteSpace(subject))
            {
                return (subject.Trim(), null);
            }

            return (null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        return ("admin", null);
    }

    private static (VersionAccess Access, IResult? Error) ParseAccess(HttpContext context, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (VersionAccess.Private, null);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "public" => (VersionAccess.Public, null),
            "protected" => (VersionAccess.Protected, null),
            "private" => (VersionAccess.Private, null),
            _ => (VersionAccess.Private, StandardErrorHelpers.CreateBadRequest(
                context,
                "Unsupported accessPermission value.",
                ["Supported values: private, protected, public."])),
        };
    }

    private static IResult MomentWithSession(long moment, Guid sessionId) =>
        Results.Json(
            new VersionMomentResponse { Success = true, Moment = moment, SessionId = ToWireGuid(sessionId) },
            VersionManagementJsonContext.Default.VersionMomentResponse,
            contentType: "application/json");

    private static Guid? ParseOptionalSessionId(IReadOnlyDictionary<string, StringValues>? values)
    {
        if (values is null)
        {
            return null;
        }

        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "sessionId");
        return Guid.TryParse(raw?.Trim(), out var parsed) ? parsed : null;
    }

    private static string DifferenceTypeToString(VersionDifferenceType type) => type switch
    {
        VersionDifferenceType.Insert => "insert",
        VersionDifferenceType.Update => "update",
        VersionDifferenceType.Delete => "delete",
        _ => type.ToString().ToLower(CultureInfo.InvariantCulture),
    };
}
