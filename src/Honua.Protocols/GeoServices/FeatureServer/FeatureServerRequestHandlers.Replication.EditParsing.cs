// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Core.Configuration;
using System.Collections.Immutable;
using Honua.Infrastructure.Licensing;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

// Behavior reference: Replication durability
// Uses IChangeTracker for monotonic generation counters and incremental delta extraction

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static bool TryParseSynchronizeReplicaEdits(
        string editsJson,
        ReplicaLayerV2[] replicaLayers,
        out ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        out string? error)
    {
        layerEdits = ImmutableArray<ReplicaUploadLayerEdits>.Empty;
        error = null;

        var storageByPublicId = replicaLayers
            .DistinctBy(layer => layer.PublicLayerId)
            .ToDictionary(layer => layer.PublicLayerId, layer => layer.StorageLayerId);

        // BH5-014: build a per-layer resource lookup so TryReadObjectId can resolve the
        // primary OID field name from the layer's schema rather than relying on hardcoded names.
        var resourceByPublicId = replicaLayers
            .DistinctBy(layer => layer.PublicLayerId)
            .ToDictionary(layer => layer.PublicLayerId, layer => layer.Resource);

        if (!TryClassifySynchronizeReplicaEdits(editsJson, out var editsShape, out error))
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<ReplicaUploadLayerEdits>();

        // BH5-013: route any successfully-parsed per-layer payload through the per-layer path,
        // including no-op payloads where every layer has empty Adds/Updates/Deletes arrays (e.g.
        // a client acknowledging receipt on a read-only replica). The Any() guard that was here
        // caused all-empty per-layer payloads to fall through to the legacy flat-form branch,
        // where the per-layer JSON objects were re-deserialized as GeoServicesFeature[] and
        // submitted as phantom creates against the first replica layer.
        if (editsShape == SynchronizeReplicaEditsShape.PerLayer)
        {
            SynchronizeReplicaLayerEdits[]? perLayer;
            try
            {
                perLayer = System.Text.Json.JsonSerializer.Deserialize(
                    editsJson, FeatureServerJsonContext.Default.SynchronizeReplicaLayerEditsArray);
            }
            catch (System.Text.Json.JsonException)
            {
                error = "edits must be a valid JSON array of per-layer edit objects.";
                return false;
            }

            if (perLayer is null)
            {
                error = "edits must be a valid JSON array of per-layer edit objects.";
                return false;
            }

            // Each accepted entry becomes one ReplicaUploadLayerEdits whose edit slots restart at zero,
            // and conflicts are keyed by (layerId, slot) for client-state attachment. A repeated layer
            // id would therefore collide two entries' slots and attach both conflicts to the later
            // payload, so a resolution could write the wrong client state. The GSR per-layer edits
            // shape has no meaning for a repeated layer either, so reject it.
            var seenLayerIds = new HashSet<int>();

            foreach (var entry in perLayer)
            {
                if (entry.Features is not null &&
                    (entry.Adds is not null || entry.Updates is not null || entry.Deletes is not null || entry.DeleteIds is not null)
                    || entry.Deletes is not null && entry.DeleteIds is not null)
                {
                    error = "Use one feature edit envelope per layer; do not mix nested and top-level operations or delete aliases.";
                    return false;
                }
                if (entry.Attachments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                    (entry.Attachments.ValueKind != JsonValueKind.Object || entry.Attachments.EnumerateObject().Any(property =>
                        property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() != 0)))
                {
                    error = "Attachment uploads are not supported by synchronizeReplica; submit feature edits separately.";
                    return false;
                }
                if (entry.Features is { } nested)
                {
                    entry.Adds = nested.Adds;
                    entry.Updates = nested.Updates;
                    entry.Deletes = nested.DeleteIds;
                }
                else
                {
                    entry.Deletes ??= entry.DeleteIds;
                }
                if (!storageByPublicId.TryGetValue(entry.Id, out var storageLayerId))
                {
                    error = $"edits reference layer {entry.Id} which is not part of this replica.";
                    return false;
                }

                if (!seenLayerIds.Add(entry.Id))
                {
                    error = $"edits list layer {entry.Id} more than once; combine its edits into a single entry.";
                    return false;
                }

                var edits = ImmutableArray.CreateBuilder<ReplicaUploadEdit>();
                if (entry.Adds is not null)
                {
                    foreach (var add in entry.Adds)
                    {
                        edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: add));
                    }
                }

                if (entry.Updates is not null)
                {
                    // BH5-014: resolve the OID field name from the layer's schema so updates on
                    // layers with a custom ObjectId field name are correctly keyed for conflict detection.
                    var layerResource = resourceByPublicId[entry.Id];
                    foreach (var update in entry.Updates)
                    {
                        edits.Add(new ReplicaUploadEdit(
                            FeatureEditOperationKind.Update,
                            ObjectId: TryReadObjectId(update, layerResource),
                            Payload: update));
                    }
                }

                if (entry.Deletes is not null)
                {
                    foreach (var deleteId in entry.Deletes)
                    {
                        edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Delete, ObjectId: deleteId, Payload: null));
                    }
                }

                if (edits.Count > 0)
                {
                    builder.Add(new ReplicaUploadLayerEdits(entry.Id, storageLayerId, edits.ToImmutable()));
                }
            }

            layerEdits = builder.ToImmutable();
            return true;
        }

        if (editsShape == SynchronizeReplicaEditsShape.EmptyArray)
        {
            return true;
        }

        // Legacy flat form: an array of features applied as adds to the first replica layer.
        GeoServicesFeature[]? features;
        try
        {
            features = System.Text.Json.JsonSerializer.Deserialize(
                editsJson, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "edits must be a valid JSON array of features or per-layer edit objects.";
            return false;
        }

        if (features is { Length: > 0 })
        {
            var firstLayer = replicaLayers[0];
            var edits = ImmutableArray.CreateBuilder<ReplicaUploadEdit>(features.Length);
            foreach (var feature in features)
            {
                edits.Add(new ReplicaUploadEdit(FeatureEditOperationKind.Create, ObjectId: null, Payload: feature));
            }

            builder.Add(new ReplicaUploadLayerEdits(firstLayer.PublicLayerId, firstLayer.StorageLayerId, edits.ToImmutable()));
        }

        layerEdits = builder.ToImmutable();
        return true;
    }

    private enum SynchronizeReplicaEditsShape
    {
        EmptyArray,
        PerLayer,
        FlatFeatures
    }

    private static bool TryClassifySynchronizeReplicaEdits(
        string editsJson,
        out SynchronizeReplicaEditsShape shape,
        out string? error)
    {
        shape = SynchronizeReplicaEditsShape.EmptyArray;
        error = null;

        System.Text.Json.JsonDocument document;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(editsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "edits must be a valid JSON array of features or per-layer edit objects.";
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                error = "edits must be a JSON array of features or per-layer edit objects.";
                return false;
            }

            var hasEntries = false;
            var allPerLayer = true;
            var allFlatFeatures = true;
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                hasEntries = true;
                if (entry.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    error = "edits array entries must be JSON objects.";
                    return false;
                }

                allPerLayer &= IsSynchronizeReplicaLayerEditObject(entry);
                allFlatFeatures &= IsGeoServicesFeatureObject(entry);
            }

            if (!hasEntries)
            {
                shape = SynchronizeReplicaEditsShape.EmptyArray;
                return true;
            }

            if (allPerLayer)
            {
                shape = SynchronizeReplicaEditsShape.PerLayer;
                return true;
            }

            if (allFlatFeatures)
            {
                shape = SynchronizeReplicaEditsShape.FlatFeatures;
                return true;
            }
        }

        error = "edits must be a JSON array containing either feature objects or per-layer edit objects.";
        return false;
    }

    private static bool IsSynchronizeReplicaLayerEditObject(System.Text.Json.JsonElement entry)
        => HasProperty(entry, "id")
           && (HasProperty(entry, "adds")
               || HasProperty(entry, "features")
               || HasProperty(entry, "deleteIds")
               || HasProperty(entry, "updates")
               || HasProperty(entry, "deletes"));

    private static bool IsGeoServicesFeatureObject(System.Text.Json.JsonElement entry)
        => HasProperty(entry, "attributes")
           || HasProperty(entry, "geometry");

    private static bool HasProperty(System.Text.Json.JsonElement entry, string propertyName)
    {
        return entry.EnumerateObject().Any(
            property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase));
    }

    private static long? TryReadObjectId(GeoServicesFeature feature, MetadataV2Object resource)
    {
        if (feature.Attributes is null)
        {
            return null;
        }

        // BH5-014: resolve the canonical OID field name from the layer's schema first.
        // FindPrimaryIdField returns the field with the 'id.primary' semantic role, falling back
        // to fields named 'objectid' or 'id'. Only if the schema yields no match do we fall
        // through to the legacy hardcoded name list for backward compatibility with ad-hoc payloads.
        var schemaOidName = resource.FindPrimaryIdField()?.Name;
        if (schemaOidName is not null && feature.Attributes.TryGetValue(schemaOidName, out var schemaValue) &&
            FeatureServerValueParser.TryConvertToLong(schemaValue, out var schemaObjectId))
        {
            return schemaObjectId;
        }

        foreach (var (key, value) in feature.Attributes)
        {
            if ((key.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("objectid", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("fid", StringComparison.OrdinalIgnoreCase)) &&
                FeatureServerValueParser.TryConvertToLong(value, out var objectId))
            {
                return objectId;
            }
        }

        return null;
    }
}
