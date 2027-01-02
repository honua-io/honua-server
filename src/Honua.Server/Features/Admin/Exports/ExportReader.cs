// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

internal sealed class ExportReader(
    ICloudFileStorage storage,
    IOptions<CloudStorageOptions> options,
    IMetadataV2GraphProvider graphProvider)
{
    internal async Task<ExportReadTarget?> ResolveCurrentAsync(
        string exportId, CancellationToken cancellationToken)
    {
        if (!ExportRequestRules.IsExportId(exportId))
        {
            return null;
        }

        var store = ExportStore.Create(storage, options.Value, exportId);
        try
        {
            var pointer = await store.ReadPointerAsync(cancellationToken).ConfigureAwait(false);
            if (pointer is null || pointer.ExportId != exportId || !IsVersion(pointer.Version) ||
                pointer.Collection != $"{pointer.Version}/{ExportCollectionDocument.FileName}")
            {
                return null;
            }

            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var current = await ResolveVersionAsync(store, pointer.Version, snapshot, cancellationToken).ConfigureAwait(false);
            if (current is null || current.Descriptor.ExportId != exportId)
            {
                return null;
            }
            return current;
        }
        catch (JsonException)
        {
            // Invalid or oversized control documents never resolve to artifact keys.
            return null;
        }
    }

    internal async Task<ExportReadTarget?> ResolvePinnedAsync(
        ExportReadTarget current, string version, CancellationToken cancellationToken)
    {
        if (!IsVersion(version))
        {
            return null;
        }
        if (version == current.Descriptor.Version)
        {
            return current;
        }
        try
        {
            var pinned = await ResolveVersionAsync(current.Store, version, current.Snapshot, cancellationToken).ConfigureAwait(false);
            return pinned?.Descriptor.ExportId == current.Descriptor.ExportId &&
                PMTilesProxySourceResolver.SameSource(current.Source, pinned.Source) ? pinned : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<ExportReadTarget?> ResolveVersionAsync(
        ExportStore store, string version, MetadataV2GraphSnapshot snapshot, CancellationToken cancellationToken)
    {
        var descriptor = await store.ReadVersionAsync(version, cancellationToken).ConfigureAwait(false);
        if (!IsDescriptor(descriptor, version))
        {
            return null;
        }

        var pmtiles = await storage.GetMetadataAsync(
            store.VersionKey(version, descriptor!.Artifacts.Pmtiles.Href), cancellationToken).ConfigureAwait(false);
        // Export always writes the full source stamp. Never use the legacy layer-only fallback.
        if (pmtiles is null || !HasSourceStamp(pmtiles))
        {
            return null;
        }
        var source = PMTilesProxySourceResolver.Resolve(snapshot, pmtiles.Metadata);
        if (source is null || !HasStorageStamp(pmtiles, snapshot.ResolveStorageLayerId(source.Publication, source.Resource)) ||
            source.Service.Metadata.Id != descriptor.SourceLayer.Service ||
            source.Resource.Metadata.Id != descriptor.SourceLayer.Layer ||
            (!string.IsNullOrWhiteSpace(PMTilesProxySourceResolver.BindingId(source)) &&
                !HasStampValue(pmtiles, PMTilesProxySourceResolver.StorageBindingIdMetadataKey)))
        {
            return null;
        }

        var fields = descriptor.Artifacts.Pmtiles.Fields.Concat(descriptor.Artifacts.Geoparquet.Fields);
        if (fields.Any(name => !IsPublicField(source.Resource, name)))
        {
            return null;
        }
        return new(store, descriptor, source, snapshot) 
        {
            ReadScope = ImmutableArchiveReadPolicy.ReadScope(pmtiles.Metadata),
            WholeLayerScope = ImmutableArchiveReadPolicy.WholeLayerScope(pmtiles.Metadata)
        };
    }

    private static bool IsPublicField(MetadataV2Object resource, string name)
    {
        var field = resource.SchemaFields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        // The publisher and GeoParquet writer synthesize this column when the schema has no id.
        return field is not null ? !field.Hidden :
            resource.FindPrimaryIdField() is null && string.Equals(name, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase);
    }

    internal Task<CloudFile?> GetFileAsync(ExportReadTarget target, string fileName, CancellationToken cancellationToken)
        => storage.GetMetadataAsync(target.Store.VersionKey(target.Descriptor.Version, fileName), cancellationToken);

    internal static bool IsAllowedFile(ExportVersion descriptor, string fileName)
        => fileName == ExportCollectionDocument.FileName || ExportCompanionFiles.FileNames.Contains(fileName) ||
           fileName == descriptor.Artifacts.Pmtiles.Href || fileName == descriptor.Artifacts.Geoparquet.Href;

    private static bool IsDescriptor(ExportVersion? descriptor, string version)
        => descriptor is { SourceLayer: not null, Artifacts.Pmtiles.Fields: not null, Artifacts.Geoparquet.Fields: not null } &&
           descriptor.Version == version && ExportRequestRules.IsExportId(descriptor.ExportId) &&
           descriptor.Validation?.Status == ExportValidation.Passed &&
           descriptor.Artifacts.Pmtiles.Href == $"{descriptor.ExportId}.pmtiles" &&
           descriptor.Artifacts.Geoparquet.Href == $"{descriptor.ExportId}.parquet";

    private static bool HasSourceStamp(CloudFile file)
        => HasStampValue(file, PMTilesProxySourceResolver.LayerIdMetadataKey) &&
           HasStampValue(file, PMTilesProxySourceResolver.ServiceIdMetadataKey) &&
           HasStampValue(file, PMTilesProxySourceResolver.ResourceIdMetadataKey) &&
           HasStampValue(file, PMTilesProxySourceResolver.PublicationIdMetadataKey);

    // Unlike the general tile proxy, paired archives always stamp the storage
    // handle. A service-local layer index cannot authorize a former store's bytes.
    private static bool HasStorageStamp(CloudFile file, int? storageLayerId)
        => storageLayerId.HasValue && file.Metadata.Any(pair =>
            string.Equals(pair.Key, PMTilesProxySourceResolver.LayerIdMetadataKey, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(pair.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var stamped) &&
            stamped == storageLayerId.Value);

    private static bool HasStampValue(CloudFile file, string name)
        => file.Metadata.Any(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value));

    internal static bool IsVersion(string? value)
        => value is { Length: > 0 and <= 96 } && char.IsAsciiLetterOrDigit(value[0]) &&
           value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}

internal sealed record ExportReadTarget(
    ExportStore Store, ExportVersion Descriptor, PMTilesPublishedSource Source, MetadataV2GraphSnapshot Snapshot)
{
    public string? ReadScope { get; init; }

    public string? WholeLayerScope { get; init; }

    public ImmutableArchive Archive => new(Source.Resource, ReadScope) { WholeLayerScope = WholeLayerScope };
}
