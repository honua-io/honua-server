// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Studio.Abstractions;

namespace Honua.Core.Features.Admin.Domain;

// Exactly one of StorageLayerId or ServiceName is set.
public sealed record LayerDeletionTarget
{
    private LayerDeletionTarget()
    {
    }

    public int? StorageLayerId { get; private init; }

    public string? ServiceName { get; private init; }

    public static LayerDeletionTarget Layer(int storageLayerId) => new() { StorageLayerId = storageLayerId };

    public static LayerDeletionTarget Service(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return new() { ServiceName = serviceName.Trim() };
    }
}

public sealed record FeatureCleanupBatchRequest(IReadOnlyList<int> LayerIds, int BatchSize);

public sealed record LayerDeletionRequest
{
    public required LayerDeletionTarget Target { get; init; }

    public Guid? ConnectionId { get; init; }

    // The built-in imported-data connection. Deleting through it also reaches layers whose storage binding names
    // no connection (GeoServices migration and older publishes), the same layers its listing shows.
    public Guid? ManagedConnectionId { get; init; }

    // Maps and apps that still name a deleted publication refuse the delete. Null only where
    // no Studio content can exist.
    public IStudioSourceReferenceIndex? StudioReferences { get; init; }
}

public sealed record LayerDeletionResult
{
    public required IReadOnlyList<int> DeletedStorageLayerIds { get; init; }

    // Layers a deleted service shared with another service keep serving there.
    public required IReadOnlyList<int> UnlinkedStorageLayerIds { get; init; }

    public required IReadOnlyList<string> ServiceNames { get; init; }

    public string? DeletedServiceName { get; init; }

    public required long DeletedFeatureRows { get; init; }

    public required IReadOnlyList<string> DeletedReplicaIds { get; init; }

    public required IReadOnlyList<string> DeletedExportIds { get; init; }

    // File Exports of a deleted layer stop being served; their Versions are kept for audit.
    public IReadOnlyList<string> UnpublishedExportIds { get; init; } = [];

    public IReadOnlyList<int> PendingFeatureCleanupLayerIds { get; init; } = [];

    public string? FeatureCleanupJobId { get; init; }

    public string? FeatureCleanupStatusUrl { get; init; }

    public string? FeatureCleanupStatus { get; init; }

    [JsonIgnore]
    public IReadOnlyList<ExportSourceLayer> DeletedExportSources { get; init; } = [];
}

public sealed record LayerReference
{
    public required string Kind { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }
}

public sealed class LayerInUseException : Exception
{
    public LayerInUseException(IReadOnlyList<LayerReference> references)
        : base(Describe(references))
    {
        References = references;
    }

    public IReadOnlyList<LayerReference> References { get; }

    private static string Describe(IReadOnlyList<LayerReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        var named = string.Join(", ", references.Select(reference => $"{reference.Kind} '{reference.Name}'"));
        var hasStudioReference = references.Any(reference =>
            !string.Equals(reference.Kind, "relationship", StringComparison.OrdinalIgnoreCase));
        return hasStudioReference
            ? $"Still used by {named}. Open the referencing item in Studio to remove the layer (and save or republish), or delete the item, then retry."
            : $"Still used by {named}. Remove these references first.";
    }
}
