// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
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
using Honua.Protocols.GeoServices.FeatureServer;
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

    private sealed record VmsLayerEntry(int PublicLayerId, int StorageLayerId, MetadataV2Object Resource);

    private sealed record VmsLayerMap(Dictionary<int, VmsLayerEntry> ByPublicId, Dictionary<int, VmsLayerEntry> ByStorageId);

    private static async Task<VmsLayerMap> ResolveAuthorizedLayerMapAsync(
        MetadataV2Service service,
        AuthorizationOperation operation,
        ContextToken call)
    {
        var byPublic = new Dictionary<int, VmsLayerEntry>();
        var byStorage = new Dictionary<int, VmsLayerEntry>();
        var graphProvider = call.Context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return new VmsLayerMap(byPublic, byStorage);
        }

        var snapshot = await graphProvider.GetCurrentAsync(call.CancellationToken).ConfigureAwait(false);
        var entries = CollectServiceLayerEntries(service, snapshot, call.Context);
        if (entries.Count == 0)
        {
            return new VmsLayerMap(byPublic, byStorage);
        }

        var (accessible, _) = await AccessPolicyHelpers.FilterAccessibleResourcesAsync(
            call.Context, entries, static e => e.Resource, service, operation, call.CancellationToken).ConfigureAwait(false);
        foreach (var entry in accessible)
        {
            byPublic.TryAdd(entry.PublicLayerId, entry);
            byStorage.TryAdd(entry.StorageLayerId, entry);
        }

        return new VmsLayerMap(byPublic, byStorage);
    }

    private static List<VmsLayerEntry> CollectServiceLayerEntries(
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context)
    {
        var entries = new List<VmsLayerEntry>();
        foreach (var publication in snapshot.Graph.Publications)
        {
            if (!string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal)
                || snapshot.ResolveResource(publication) is not { } resource
                || !TenantScopeHelpers.IsTenantVisible(context, resource, service))
            {
                continue;
            }

            var storageId = snapshot.ResolveStorageLayerId(publication) ?? snapshot.ResolveStorageLayerId(resource);
            if (storageId is null)
            {
                continue;
            }

            entries.Add(new VmsLayerEntry(publication.LayerIndex ?? storageId.Value, storageId.Value, resource));
        }

        return entries;
    }

    private static int[] IntersectAuthorizedStorageLayerIds(VmsLayerMap map, IReadOnlyList<int>? requestedPublicIds)
    {
        if (requestedPublicIds is null)
        {
            return [.. map.ByStorageId.Keys];
        }

        var resolved = new HashSet<int>();
        foreach (var publicId in requestedPublicIds)
        {
            if (map.ByPublicId.TryGetValue(publicId, out var entry))
            {
                resolved.Add(entry.StorageLayerId);
            }
        }

        return [.. resolved];
    }

    private static async Task<(VersionRestoreRowsRequest Request, VmsLayerMap? LayerMap, IResult? Error)>
        TranslateAndCheckRestoreLayersAsync(
            MetadataV2Service service,
            VersionRestoreRowsRequest parsed,
            ContextToken call)
    {
        var layerMap = await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Update, call)
            .ConfigureAwait(false);
        var translated = new List<VersionRowTarget>(parsed.Rows.Count);
        var publicOidFields = new Dictionary<int, string>();
        var checkedStorageIds = new HashSet<int>();
        foreach (var row in parsed.Rows)
        {
            if (!layerMap.ByPublicId.TryGetValue(row.LayerId, out var entry))
            {
                return (default, null, StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage));
            }

            var layerError = await EnsureUnmaskedOnceAsync(entry, checkedStorageIds, (publicOidFields, call)).ConfigureAwait(false);
            if (layerError is not null)
            {
                return (default, null, layerError);
            }

            translated.Add(new VersionRowTarget(entry.StorageLayerId, row.ObjectId));
        }

        var request = parsed with
        {
            Rows = translated,
            PublicObjectIdFieldsByLayer = publicOidFields.Count > 0 ? publicOidFields : null,
        };
        return (request, layerMap, null);
    }

    private static async Task<IResult?> EnsureUnmaskedOnceAsync(
        VmsLayerEntry entry,
        HashSet<int> checkedStorageIds,
        (Dictionary<int, string> PublicOidFields, ContextToken Call) state)
    {
        if (!checkedStorageIds.Add(entry.StorageLayerId))
        {
            return null;
        }

        var withheld = await GeoServicesWithheldFields
            .WithheldFieldNamesAsync(state.Call.Context, entry.Resource, state.Call.CancellationToken).ConfigureAwait(false);
        if (withheld.Count > 0)
        {
            return StandardErrorHelpers.CreateForbidden(
                state.Call.Context, "Cannot restore rows on a layer with withheld fields.");
        }

        if (GeoServicesObjectIdFieldResolver.ResolveObjectIdField(entry.Resource) is { } oidField)
        {
            state.PublicOidFields[entry.StorageLayerId] = oidField.Name;
        }

        return null;
    }

    private static async Task<VersionDifferenceItem[]> ProjectDifferencesAsync(
        IReadOnlyList<VersionDifferenceFeature> differences,
        VmsLayerMap layerMap,
        ContextToken call)
    {
        var withheldByLayer = new Dictionary<int, IReadOnlySet<string>>();
        var items = new List<VersionDifferenceItem>(differences.Count);
        foreach (var diff in differences)
        {
            if (!layerMap.ByStorageId.TryGetValue(diff.LayerId, out var entry))
            {
                continue;
            }

            if (!withheldByLayer.TryGetValue(diff.LayerId, out var withheld))
            {
                withheld = await GeoServicesWithheldFields
                    .WithheldFieldNamesAsync(call.Context, entry.Resource, call.CancellationToken).ConfigureAwait(false);
                withheldByLayer[diff.LayerId] = withheld;
            }

            items.Add(BuildDifferenceItem(diff, entry, withheld));
        }

        return items.ToArray();
    }

    private static VersionDifferenceItem BuildDifferenceItem(
        VersionDifferenceFeature diff,
        VmsLayerEntry entry,
        IReadOnlySet<string> withheld) => new()
        {
            LayerId = entry.PublicLayerId,
            ObjectId = ResolvePublicDifferenceObjectId(diff, entry.Resource),
            DifferenceType = DifferenceTypeToString(diff.DifferenceType),
            Geometry = diff.GeometryWkt,
            Attributes = StripWithheldJsonFields(diff.AttributesJson, withheld),
            BaseGeometry = diff.BaseGeometryWkt,
            BaseAttributes = StripWithheldJsonFields(diff.BaseAttributesJson, withheld),
            BranchGeneration = diff.BranchGeneration,
        };

    private static long ResolvePublicDifferenceObjectId(VersionDifferenceFeature diff, MetadataV2Object resource)
    {
        var oidField = GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource);
        if (oidField is null)
        {
            return diff.ObjectId;
        }

        return TryReadNumericProperty(diff.AttributesJson, oidField.Name)
            ?? TryReadNumericProperty(diff.BaseAttributesJson, oidField.Name)
            ?? diff.ObjectId;
    }

    private static long? TryReadNumericProperty(string? json, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase)
                    && FeatureServerValueParser.TryConvertToLong(property.Value, out var value)
                    && value > 0)
                {
                    return value;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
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
        var (owner, requiresForbidden) = VersionSessionOwner.TryResolve(context);
        return requiresForbidden
            ? (null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage))
            : (owner, null);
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
