// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;

namespace Honua.Server.Features.Admin.Exports;

// One routable managed layer and the change fence that proves both artifacts read the same data.
internal sealed class ExportLayerSource
{
    private readonly IChangeTracker _changeTracker;

    private ExportLayerSource(
        PMTilesPublishedSource published,
        int storageLayerId,
        long metadataRevision,
        long generation,
        IChangeTracker changeTracker)
    {
        Published = published;
        StorageLayerId = storageLayerId;
        MetadataRevision = metadataRevision;
        Generation = generation;
        _changeTracker = changeTracker;
    }

    public PMTilesPublishedSource Published { get; }

    public MetadataV2Object Resource => Published.Resource;

    public int StorageLayerId { get; }

    public long MetadataRevision { get; }

    public long Generation { get; }

    public string Revision => string.Create(
        CultureInfo.InvariantCulture, $"metadata-{MetadataRevision}:changes-{Generation}");

    internal const string UnverifiedSourceMessage =
        "Source metadata changed or could not be verified for this Export. Submit a new Export request.";

    internal static PMTilesPublishedSource? ResolveAuthorizedPublication(
        MetadataV2GraphSnapshot snapshot, TileOperationStartRequest request)
    {
        if (snapshot.Revision != request.ExportMetadataRevision ||
            request.ExportPublicationId is not { Length: > 0 } publicationId ||
            request.LayerId is not { } layerId)
        {
            return null;
        }

        var source = PMTilesProxySourceResolver.ResolvePublication(snapshot, publicationId);
        return source is not null &&
            string.Equals(source.Service.Metadata.Id, request.ServiceId, StringComparison.Ordinal) &&
            (source.Publication.LayerIndex ?? snapshot.ResolveStorageLayerId(source.Publication)) == layerId
                ? source
                : null;
    }

    public static async Task<ExportLayerSource> OpenAsync(
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider services,
        TileOperationStartRequest request,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var published = ResolveAuthorizedPublication(snapshot, request)
            ?? throw new ExportException(UnverifiedSourceMessage);

        if (snapshot.ResolveStorageBinding(published.Publication) is not { } binding
            || !FeatureStorageMapping.IsServerManagedTable(published.Resource, binding))
        {
            throw new ExportException(
                "Export needs a layer stored in Honua's managed feature table, whose edits it can fence.");
        }

        var changeTracker = services.GetService<IChangeTracker>();
        if (changeTracker is null or NoOpChangeTracker)
        {
            throw new ExportException("Export needs edit change tracking, which this data provider does not record.");
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(published.Publication)
            ?? snapshot.ResolveStorageLayerId(published.Resource)
            ?? request.LayerId!.Value;
        var generation = await changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        return new ExportLayerSource(published, storageLayerId, snapshot.Revision, generation, changeTracker);
    }

    public async Task<IFeatureReader> ResolveReaderAsync(
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var router = services.GetService<FeatureProviderQueryRouter>();
        if (router is null)
        {
            throw new ExportException("Export requires binding-aware managed relation validation.");
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Revision != MetadataRevision)
        {
            throw new ExportException("Source metadata changed before the Export could read its layer.");
        }

        var reader = await router.ResolveReaderAsync(
            snapshot,
            Published.Service,
            Published.Resource,
            Published.Publication,
            StorageLayerId,
            FeatureProviderReadOperation.Query,
            cancellationToken).ConfigureAwait(false);
        // The provider checks relation identity (including schema/search_path), the managed
        // column shape and the layer partition. A same-named table is not sufficient.
        if (reader is not IManagedFeatureWriteSupport support
            || !await support.SupportsManagedWritesAsync(StorageLayerId, cancellationToken).ConfigureAwait(false))
        {
            throw new ExportException("Export requires the canonical managed relation and layer partition.");
        }

        return reader;
    }

    // Unchanged metadata and no committed edit to the layer since the fence opened.
    public async Task<bool> IsUnchangedAsync(IMetadataV2GraphProvider graphProvider, CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Revision != MetadataRevision)
        {
            return false;
        }

        return !await _changeTracker.HasLayerChangedSinceAsync(Generation, StorageLayerId, cancellationToken).ConfigureAwait(false);
    }
}

internal class ExportException(string message) : Exception(message);

// The pointer may name the version, so the version must be kept.
internal sealed class ExportActivationUnknownException(string message) : ExportException(message);
