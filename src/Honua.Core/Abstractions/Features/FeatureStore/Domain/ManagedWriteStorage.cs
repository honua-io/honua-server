// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Domain;

// Whether the managed feature writer can serve a publication's storage. A publication bound to a
// source table must use a writer bound to that table.
public static class ManagedWriteStorage
{
    // Returned to callers on some surfaces, so it never names the table, which is internal.
    public const string WriteRefusal =
        "This server cannot edit this layer, because it is a raster layer or is published over a source table. " +
        "For a source table, edit that table directly and refresh the layer, or republish the data into the managed feature store.";

    private static readonly HashSet<string> _editCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        MetadataV2EditCapabilities.Create,
        MetadataV2EditCapabilities.Update,
        MetadataV2EditCapabilities.Delete,
        MetadataV2EditCapabilities.Editing
    };

    // The table behind the publication when the managed writer cannot serve it, otherwise null. A raster is never written
    // as features.
    public static string? SourceTableOf(MetadataV2GraphSnapshot snapshot, MetadataV2Layer publication)
        => SourceTableOf(snapshot, publication, FeatureStorageMapping.DefaultManagedFeatureSchema);

    public static string? SourceTableOf(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string? managedSchema)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);

        var binding = snapshot.ResolveStorageBinding(publication);
        if (snapshot.ResolveResource(publication) is { Type: MetadataV2ObjectType.RasterDataset } raster)
        {
            return binding?.Locator ?? raster.Metadata.Name;
        }

        return binding is null ? null : ResolveBoundTable(snapshot, binding, managedSchema);
    }

    private static string? ResolveBoundTable(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2StorageBinding binding,
        string? managedSchema)
    {
        if (binding.StorageType is not (MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView)
            || !snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
        {
            return UnmappableBindingLabel(binding);
        }

        try
        {
            var mapping = FeatureStorageMapping.FromMetadata(resource, binding);
            if (binding.StorageType == MetadataV2StorageType.SqlView)
            {
                return mapping.QualifiedName;
            }

            var isManagedConnection = string.IsNullOrWhiteSpace(binding.ConnectionId)
                || string.Equals(binding.ConnectionId, "managed", StringComparison.OrdinalIgnoreCase);
            return isManagedConnection && mapping.SupportsManagedWritesInSchema(managedSchema)
                ? null
                : mapping.QualifiedName;
        }
        catch (InvalidOperationException)
        {
            // Fail closed when a binding cannot be verified as a managed writable table.
            return UnmappableBindingLabel(binding);
        }
    }

    private static string UnmappableBindingLabel(MetadataV2StorageBinding binding)
        => string.IsNullOrWhiteSpace(binding.Locator) ? binding.Metadata.Id : binding.Locator;

    // The publication as editing clients should see it: unchanged when the managed writer serves its
    // storage, otherwise with every edit capability removed.
    public static MetadataV2Layer WithoutUnservableEdits(
        MetadataV2GraphSnapshot snapshot, MetadataV2Service service, MetadataV2Layer publication)
    {
        if (SourceTableOf(snapshot, publication) is null)
        {
            return publication;
        }

        var readOnly = MetadataV2EditCapabilities.Resolve(service, publication)
            .Where(static capability => !_editCapabilities.Contains(capability))
            .ToArray();
        return publication with { Capabilities = readOnly.Length == 0 ? ["Query"] : readOnly };
    }
}

// Source writer availability belongs to the same metadata snapshot as the publication IDs.
public sealed record PublicationEditAvailability(MetadataV2GraphSnapshot Snapshot, IReadOnlySet<string>? WritableSources = null)
{
    public MetadataV2Layer Project(MetadataV2Service service, MetadataV2Layer publication) =>
        WritableSources?.Contains(publication.Metadata.Id) == true
            ? publication
            : ManagedWriteStorage.WithoutUnservableEdits(Snapshot, service, publication);
}
