// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private sealed record VmsLayerEntry(int PublicLayerId, int StorageLayerId, MetadataV2Object Resource)
    {
        public required MetadataV2Layer Publication { get; init; }

        // Layers of a dataset with the same view show the same rows.
        public required (string DatasetId, string Filters) View { get; init; }

        public bool HasFilter => !string.IsNullOrWhiteSpace(Publication.PermanentFilter?.Expression);
    }

    private sealed record VmsLayerMap(Dictionary<int, VmsLayerEntry> ByPublicId, Dictionary<int, VmsLayerEntry> ByStorageId)
    {
        public IEnumerable<MetadataV2Layer> Publications
            => ByStorageId.Values.Select(static entry => entry.Publication).DistinctBy(static layer => layer.ResourceId);

        // Versions store edits by dataset, so a dataset that the service publishes more than once is read through one of
        // the layers asked for: one without a filter where there is one, because it shows every row the others do.
        public VmsLayerMap ThroughLayers(IEnumerable<int>? publicIds)
        {
            var asked = publicIds is null
                ? ByPublicId.Values
                : publicIds.Distinct().Select(publicId => ByPublicId.GetValueOrDefault(publicId)).OfType<VmsLayerEntry>();
            return this with
            {
                ByStorageId = asked.GroupBy(static entry => entry.StorageLayerId).ToDictionary(static layers => layers.Key, OnlyLayer)
            };
        }

        // The layer that each storage number means, whatever the caller may do with it. Null when the number alone names none.
        public IReadOnlyDictionary<int, VmsLayerEntry?> ByNumber { get; init; } = new Dictionary<int, VmsLayerEntry?>();

        public bool Has(RequestedResolution requested)
        {
            var number = requested.Resolution.LayerId;
            return requested.ServiceLayerId is { } serviceLayerId
                ? ByPublicId.GetValueOrDefault(serviceLayerId)?.StorageLayerId == number
                : ByStorageId.ContainsKey(number)
                    && (ByNumber.GetValueOrDefault(number) is not { } meant || ByPublicId.GetValueOrDefault(meant.PublicLayerId)?.View == meant.View);
        }

        // Null when two resolutions of one dataset name layers that show different rows.
        public VmsLayerMap? ThroughLayersOf(IReadOnlyList<RequestedResolution> resolutions)
        {
            var chosen = resolutions.Select(LayerOf).GroupBy(static entry => entry.StorageLayerId).ToArray();
            return chosen.Any(static layers => layers.DistinctBy(static entry => entry.View).Skip(1).Any())
                ? null
                : this with { ByStorageId = chosen.ToDictionary(static layers => layers.Key, static layers => layers.First()) };
        }

        private VmsLayerEntry LayerOf(RequestedResolution requested)
            => requested.ServiceLayerId is { } serviceLayerId
                ? ByPublicId[serviceLayerId]
                : ByNumber.GetValueOrDefault(requested.Resolution.LayerId)
                    ?? throw new PublishedLayerNotNamedException(ByStorageId[requested.Resolution.LayerId].Resource.Metadata.Id);

        private static VmsLayerEntry OnlyLayer(IGrouping<int, VmsLayerEntry> layers)
            => layers.FirstOrDefault(static entry => !entry.HasFilter)
                ?? (layers.DistinctBy(static entry => entry.View).Skip(1).Any()
                    ? throw new PublishedLayerNotNamedException(layers.First().Resource.Metadata.Id)
                    : layers.First());
    }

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
        var byNumber = LayersMeantByNumber(snapshot, service, entries);
        if (operation == AuthorizationOperation.Update)
        {
            entries.RemoveAll(entry => MetadataV2EditCapabilities
                .SupportsDeclared(service, entry.Publication, MetadataV2EditCapabilities.Update) == false);
        }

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

        return new VmsLayerMap(byPublic, byStorage) { ByNumber = byNumber };
    }

    private static Dictionary<int, VmsLayerEntry?> LayersMeantByNumber(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        IEnumerable<VmsLayerEntry> entries)
    {
        var meant = SharedLayerName.SharedBy(snapshot, snapshot.PublicationsForService(service.Metadata.Id));
        return entries.GroupBy(static entry => entry.StorageLayerId).ToDictionary(
            static layers => layers.Key,
            layers => layers
                .Where(entry => meant.Means(entry.Publication))
                .OrderByDescending(static entry => entry.Publication.IsPrimary)
                .ThenBy(static entry => entry.Publication.PublicationType == MetadataV2LayerType.StacCollection)
                .ThenBy(static entry => entry.PublicLayerId)
                .FirstOrDefault());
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
                || !snapshot.IsRoutable(publication, ServiceProtocols.FeatureServer)
                || snapshot.ResolveResource(publication) is not { Type: not MetadataV2ObjectType.RasterDataset } resource
                || !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
            {
                continue;
            }

            var storageId = snapshot.ResolveStorageLayerId(publication) ?? snapshot.ResolveStorageLayerId(resource);
            if (storageId is null)
            {
                continue;
            }

            entries.Add(new VmsLayerEntry(publication.LayerIndex ?? storageId.Value, storageId.Value, resource)
            {
                Publication = publication,
                View = LayerReadSecurityTarget.ViewOf(snapshot, resource, publication)
            });
        }

        return entries;
    }

    private static async Task<(IResult? Gate, MetadataV2Service? Service, IReadOnlyDictionary<string, StringValues>? Values, Guid VersionId)>
        AuthorizeVersionEditAsync(RouteVersionCall call, IVersionManager versionManager, CancellationToken cancellationToken)
    {
        var authorized = await AuthorizeReadServiceAndVersionAsync(
            call.ServiceId, call.VersionGuid, call.Context, versionManager, cancellationToken).ConfigureAwait(false);
        return authorized.Gate is null
            && await RequireFeatureLayerAsync(authorized.Service!, new ContextToken(call.Context, cancellationToken)).ConfigureAwait(false) is { } refusal
                ? (refusal, null, null, Guid.Empty)
                : authorized;
    }

    // A version holds edits of features, so a service without a feature layer has nothing to version.
    private static async Task<IResult?> RequireFeatureLayerAsync(MetadataV2Service service, ContextToken call)
    {
        var graphProvider = call.Context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(call.CancellationToken).ConfigureAwait(false);
        return CollectServiceLayerEntries(service, snapshot, call.Context).Count > 0
            ? null
            : StandardErrorHelpers.CreateBadRequest(call.Context, "This service has no feature layers. Version management covers feature layers only.");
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

        var restoredThrough = parsed.Rows.Select(static row => row.LayerId).Distinct().ToArray();
        if (MixViewsOfOneDataset(restoredThrough.Select(publicId => layerMap.ByPublicId[publicId])))
        {
            return (default, null, StandardErrorHelpers.CreateBadRequest(
                call.Context, "Layers with different filters over one dataset cannot be restored together. Send one request for each layer."));
        }

        var request = parsed with
        {
            Rows = translated,
            PublicObjectIdFieldsByLayer = publicOidFields.Count > 0 ? publicOidFields : null,
        };
        return (request, layerMap.ThroughLayers(restoredThrough), null);
    }

    private static bool MixViewsOfOneDataset(IEnumerable<VmsLayerEntry> entries)
        => entries
            .GroupBy(static entry => entry.StorageLayerId)
            .Any(static layers => layers.DistinctBy(static entry => entry.View).Skip(1).Any());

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
