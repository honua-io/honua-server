// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;

namespace Honua.Server.Features.Admin.Exports;

// One routable layer (managed or source-backed) and the change or snapshot fence that proves
// both artifacts read the same data.
internal sealed class ExportLayerSource
{
    private readonly IChangeTracker? _changeTracker;
    private readonly IFeatureReader? _sourceReader;
    private readonly string? _initialSnapshotToken;
    private readonly bool _isSourceBacked;

    private sealed record OpenState
    {
        public required PMTilesPublishedSource Published { get; init; }
        public required int StorageLayerId { get; init; }
        public required long MetadataRevision { get; init; }
        public long Generation { get; init; }
        public IChangeTracker? ChangeTracker { get; init; }
        public IFeatureReader? SourceReader { get; init; }
        public string? SnapshotToken { get; init; }
        public bool IsSourceBacked { get; init; }
    }

    private ExportLayerSource(OpenState state)
    {
        Published = state.Published;
        StorageLayerId = state.StorageLayerId;
        MetadataRevision = state.MetadataRevision;
        Generation = state.Generation;
        _changeTracker = state.ChangeTracker;
        _sourceReader = state.SourceReader;
        _initialSnapshotToken = state.SnapshotToken;
        _isSourceBacked = state.IsSourceBacked;
    }

    public PMTilesPublishedSource Published { get; }

    public MetadataV2Object Resource => Published.Resource;

    public int StorageLayerId { get; }

    public long MetadataRevision { get; }

    public long Generation { get; }

    public string Revision => _isSourceBacked
        ? string.Create(CultureInfo.InvariantCulture, $"metadata-{MetadataRevision}:snapshot-{ShortDigest(_initialSnapshotToken!)}")
        : string.Create(CultureInfo.InvariantCulture, $"metadata-{MetadataRevision}:changes-{Generation}");

    internal enum ExportBindingMode
    {
        Unsupported,
        ManagedTable,
        SourceBacked
    }

    public static bool IsSupportedBinding(MetadataV2Object resource, MetadataV2StorageBinding binding)
        => ResolveBindingMode(resource, binding) != ExportBindingMode.Unsupported;

    internal static ExportBindingMode ResolveBindingMode(
        MetadataV2Object resource,
        MetadataV2StorageBinding binding)
    {
        if (FeatureStorageMapping.IsServerManagedTable(resource, binding))
        {
            return ExportBindingMode.ManagedTable;
        }

        if (binding.StorageType is MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView)
        {
            try
            {
                if (FeatureStorageMapping.FromMetadata(resource, binding).IsSourceBacked)
                {
                    return ExportBindingMode.SourceBacked;
                }
            }
            catch (InvalidOperationException)
            {
                // Incomplete or malformed storage binding is rejected below.
            }
        }

        return ExportBindingMode.Unsupported;
    }

    public static async Task<ExportLayerSource> OpenAsync(
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider services,
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var published = PMTilesProxySourceResolver.ResolveForPublish(snapshot, serviceId, layerId)
            ?? throw new ExportException("The export target is not a routable layer of the service.");
        var mode = snapshot.ResolveStorageBinding(published.Publication) is { } binding
            ? ResolveBindingMode(published.Resource, binding)
            : ExportBindingMode.Unsupported;
        if (mode == ExportBindingMode.Unsupported)
        {
            throw new ExportException(
                "Export needs a layer backed by Honua's managed feature table or a supported PostgreSQL/PostGIS source table.");
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(published.Publication)
            ?? snapshot.ResolveStorageLayerId(published.Resource)
            ?? layerId;
        var target = (snapshot, published, storageLayerId);
        return mode == ExportBindingMode.SourceBacked
            ? await OpenSourceBackedAsync(target, services, cancellationToken).ConfigureAwait(false)
            : await OpenManagedAsync(target, services, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ExportLayerSource> OpenManagedAsync(
        (MetadataV2GraphSnapshot Snapshot, PMTilesPublishedSource Published, int StorageLayerId) target,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var changeTracker = services.GetService<IChangeTracker>();
        if (changeTracker is null or NoOpChangeTracker)
        {
            throw new ExportException("Export needs edit change tracking, which this data provider does not record.");
        }

        var generation = await changeTracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        return new ExportLayerSource(new OpenState
        {
            Published = target.Published,
            StorageLayerId = target.StorageLayerId,
            MetadataRevision = target.Snapshot.Revision,
            Generation = generation,
            ChangeTracker = changeTracker,
            IsSourceBacked = false
        });
    }

    public async Task<IFeatureReader> ResolveReaderAsync(
        IMetadataV2GraphProvider graphProvider,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (_isSourceBacked && _sourceReader is not null)
        {
            return _sourceReader;
        }

        var router = services.GetService<FeatureProviderQueryRouter>()
            ?? throw new ExportException("Export requires binding-aware storage relation validation.");

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var reader = await router.ResolveReaderAsync(
            snapshot,
            Published.Service,
            Published.Resource,
            Published.Publication,
            StorageLayerId,
            FeatureProviderReadOperation.Query,
            cancellationToken).ConfigureAwait(false);
        if (_isSourceBacked)
        {
            return reader;
        }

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

        if (_isSourceBacked)
        {
            var currentToken = await CaptureSnapshotTokenAsync(_sourceReader!, StorageLayerId, cancellationToken)
                .ConfigureAwait(false);
            return string.Equals(currentToken, _initialSnapshotToken, StringComparison.Ordinal);
        }

        return !await _changeTracker!.HasLayerChangedSinceAsync(Generation, StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ExportLayerSource> OpenSourceBackedAsync(
        (MetadataV2GraphSnapshot Snapshot, PMTilesPublishedSource Published, int StorageLayerId) target,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var router = services.GetService<FeatureProviderQueryRouter>()
            ?? throw new ExportException("Export requires binding-aware storage relation validation.");
        var reader = await router.ResolveReaderAsync(
            target.Snapshot,
            target.Published.Service,
            target.Published.Resource,
            target.Published.Publication,
            target.StorageLayerId,
            FeatureProviderReadOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var token = await CaptureSnapshotTokenAsync(reader, target.StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
        return new ExportLayerSource(new OpenState
        {
            Published = target.Published,
            StorageLayerId = target.StorageLayerId,
            MetadataRevision = target.Snapshot.Revision,
            SourceReader = reader,
            SnapshotToken = token,
            IsSourceBacked = true
        });
    }

    private static async Task<string> CaptureSnapshotTokenAsync(
        IFeatureReader reader,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        if (reader is IFeatureSourceSnapshotFence fence)
        {
            return await fence.CaptureSnapshotTokenAsync(cancellationToken).ConfigureAwait(false);
        }

        var count = await reader.CountAsync(storageLayerId, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        var extent = await reader.GetExtentAsync(storageLayerId, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        return extent is not { } box
            ? string.Create(CultureInfo.InvariantCulture, $"count:{count}:extent:none")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"count:{count}:extent:{box.MinX:R},{box.MinY:R},{box.MaxX:R},{box.MaxY:R}");
    }

    private static string ShortDigest(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}

internal class ExportException(string message) : Exception(message);

// The pointer may name the version, so the version must be kept.
internal sealed class ExportActivationUnknownException(string message) : ExportException(message);
