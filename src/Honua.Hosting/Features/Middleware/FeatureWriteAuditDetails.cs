// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Middleware;

// Names a feature write's Layer, Services, objects and person, so the audit row reads without the storage layer id.
internal static class FeatureWriteAuditDetails
{
    internal const int MaxObjectIds = 100;

    internal readonly record struct AuditedLayer(string ResourceId, string? LayerName, IReadOnlyList<string> ServiceNames)
    {
        public int StorageLayerId { get; init; }
    }

    public static bool CreatesOnly(FeatureEditBatch batch)
        => batch.Operations.IsDefaultOrEmpty
            ? OrEmpty(batch.Updates).IsEmpty && OrEmpty(batch.Deletes).IsEmpty
            : batch.Operations.All(static operation => operation.Kind == FeatureEditOperationKind.Create);

    public static JsonArray ObjectIds(FeatureEditBatch batch, ImmutableArray<long> createdIds)
    {
        var requested = batch.Operations.IsDefaultOrEmpty
            ? OrEmpty(batch.Updates).Select(static feature => feature.Id).Concat(OrEmpty(batch.Deletes))
            : batch.Operations.Select(static operation => operation.ObjectId ?? operation.Feature?.Id ?? 0);
        var ids = new JsonArray();
        foreach (var id in OrEmpty(createdIds).Concat(requested).Where(static id => id > 0).Distinct().Take(MaxObjectIds))
        {
            ids.Add(JsonValue.Create(id));
        }

        return ids;
    }

    // A failed name lookup still records the write, under its storage layer id.
    public static async Task<AuditedLayer> ResolveLayerAsync(
        HttpContext? context, int storageLayerId, CancellationToken cancellationToken)
    {
        var fallback = new AuditedLayer(storageLayerId.ToString(CultureInfo.InvariantCulture), null, [])
        {
            StorageLayerId = storageLayerId,
        };
        try
        {
            if (context?.RequestServices?.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
            {
                return fallback;
            }

            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            return Resolve(snapshot, storageLayerId) ?? fallback;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    private static AuditedLayer? Resolve(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        if (snapshot.ResolveStorageResource(storageLayerId).Resource is not { } resource)
        {
            return null;
        }

        var serviceNames = snapshot.PublicationsForStorageLayer(storageLayerId)
            .Where(publication => string.Equals(publication.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
            .Select(publication => snapshot.FindServiceByNameOrId(publication.ServiceId)?.Metadata.Name)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new AuditedLayer(resource.Metadata.Id, resource.Metadata.Name, serviceNames) { StorageLayerId = storageLayerId };
    }

    public static string Compose(JsonObject details, AuditedLayer layer, ClaimsPrincipal? principal)
    {
        details["storageLayerId"] = layer.StorageLayerId;
        AddIfPresent(details, "layerName", layer.LayerName);
        if (layer.ServiceNames.Count > 0)
        {
            details["serviceNames"] = new JsonArray(layer.ServiceNames.Select(static name => (JsonNode?)name).ToArray());
        }

        AddIfPresent(details, AuditEvent.ActorNameDetail, AuditActorIdentity.DisplayName(principal));
        AddIfPresent(details, AuditEvent.ActorSubjectDetail, AuditActorIdentity.Subject(principal));
        return details.ToJsonString();
    }

    private static void AddIfPresent(JsonObject details, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            details[key] = value;
        }
    }

    private static ImmutableArray<T> OrEmpty<T>(ImmutableArray<T> items) => items.IsDefault ? [] : items;
}
