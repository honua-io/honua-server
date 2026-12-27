// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private readonly ExportTarget _target;
    private readonly string _definitionDigest;

    private sealed record ExportTarget(string ServiceId, int LayerId);

    private sealed record OpenState
    {
        public required PMTilesPublishedSource Published { get; init; }
        public required int StorageLayerId { get; init; }
        public required long MetadataRevision { get; init; }
        public required ExportTarget Target { get; init; }
        public required string DefinitionDigest { get; init; }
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
        _target = state.Target;
        _definitionDigest = state.DefinitionDigest;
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

    internal static bool IsParameterizedSqlQuery(
        MetadataV2GraphSnapshot snapshot,
        PublicExportLayerTarget target)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(target);
        return snapshot.Graph.Publications.Any(candidate =>
            snapshot.IsRoutable(candidate) &&
            string.Equals(candidate.ServiceId, target.ServiceId, StringComparison.Ordinal) &&
            string.Equals(candidate.ResourceId, target.ResourceId, StringComparison.Ordinal) &&
            (target.LayerId is null || string.Equals(candidate.Metadata.Id, target.LayerId, StringComparison.Ordinal)) &&
            snapshot.ResolveStorageBinding(candidate) is
            {
                StorageType: MetadataV2StorageType.SqlQuery,
                SqlQuery.Parameters.Count: > 0
            });
    }

    internal static ExportBindingMode ResolveBindingMode(
        MetadataV2Object resource,
        MetadataV2StorageBinding binding)
    {
        if (FeatureStorageMapping.IsServerManagedTable(resource, binding))
        {
            return ExportBindingMode.ManagedTable;
        }

        if (binding.StorageType == MetadataV2StorageType.SqlQuery &&
            binding.SqlQuery is { Parameters.Count: > 0 })
        {
            return ExportBindingMode.Unsupported;
        }

        if (binding.StorageType is MetadataV2StorageType.RelationalTable
            or MetadataV2StorageType.SqlView
            or MetadataV2StorageType.SqlQuery)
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
        var binding = snapshot.ResolveStorageBinding(published.Publication);
        if (binding is { StorageType: MetadataV2StorageType.SqlQuery, SqlQuery.Parameters.Count: > 0 })
        {
            throw new ExportException(
                "Parameterized SQL query layers cannot be exported as static snapshots.");
        }

        var mode = binding is not null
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
        var target = new OpenTarget
        {
            Snapshot = snapshot,
            Published = published,
            StorageLayerId = storageLayerId,
            Export = new ExportTarget(serviceId, layerId)
        };
        return mode == ExportBindingMode.SourceBacked
            ? await OpenSourceBackedAsync(target, services, cancellationToken).ConfigureAwait(false)
            : await OpenManagedAsync(target, services, cancellationToken).ConfigureAwait(false);
    }

    private sealed record OpenTarget
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required PMTilesPublishedSource Published { get; init; }
        public required int StorageLayerId { get; init; }
        public required ExportTarget Export { get; init; }
    }

    private static async Task<ExportLayerSource> OpenManagedAsync(
        OpenTarget target,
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
            Target = target.Export,
            DefinitionDigest = DefinitionDigest(target.Snapshot, target.Published),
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

    // Unchanged layer definition and no committed edit to the layer since the fence opened.
    public async Task<bool> IsUnchangedAsync(IMetadataV2GraphProvider graphProvider, CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (PMTilesProxySourceResolver.ResolveForPublish(snapshot, _target.ServiceId, _target.LayerId) is not { } published
            || !string.Equals(DefinitionDigest(snapshot, published), _definitionDigest, StringComparison.Ordinal))
        {
            return false;
        }

        if (_isSourceBacked)
        {
            using var layerScope = LayerDefinitionFilterScope.Push(Published.Publication);
            var currentToken = await CaptureSnapshotTokenAsync(_sourceReader!, StorageLayerId, cancellationToken)
                .ConfigureAwait(false);
            return string.Equals(currentToken, _initialSnapshotToken, StringComparison.Ordinal);
        }

        return !await _changeTracker!.HasLayerChangedSinceAsync(Generation, StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ExportLayerSource> OpenSourceBackedAsync(
        OpenTarget target,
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
        using var layerScope = LayerDefinitionFilterScope.Push(target.Published.Publication);
        var token = await CaptureSnapshotTokenAsync(reader, target.StorageLayerId, cancellationToken)
            .ConfigureAwait(false);
        return new ExportLayerSource(new OpenState
        {
            Published = target.Published,
            StorageLayerId = target.StorageLayerId,
            MetadataRevision = target.Snapshot.Revision,
            Target = target.Export,
            DefinitionDigest = DefinitionDigest(target.Snapshot, target.Published),
            SourceReader = reader,
            SnapshotToken = token,
            IsSourceBacked = true
        });
    }

    [RequiresPublishedLayerScope]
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

    // Covers only the records this layer is read and published through. The server rewrites extents and
    // edit dates after data edits, which the change or snapshot fence already covers, and any other
    // catalog write leaves this layer's export valid.
    private static string DefinitionDigest(MetadataV2GraphSnapshot snapshot, PMTilesPublishedSource published)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteDefinition(writer, snapshot, published);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteDefinition(Utf8JsonWriter writer, MetadataV2GraphSnapshot snapshot, PMTilesPublishedSource published)
    {
        var context = MetadataV2JsonContext.Default;
        writer.WriteStartArray();
        JsonSerializer.Serialize(writer, WithoutServerMaintainedValues(published.Service), context.MetadataV2Service);
        JsonSerializer.Serialize(writer, published.Publication with
        {
            Metadata = published.Publication.Metadata with { UpdatedAt = null }
        }, context.MetadataV2Layer);
        JsonSerializer.Serialize(writer, WithoutServerMaintainedValues(published.Resource), context.MetadataV2Object);
        if (snapshot.ResolveStorageBinding(published.Publication) is { } binding)
        {
            JsonSerializer.Serialize(writer, binding, context.MetadataV2StorageBinding);
        }
        else
        {
            writer.WriteNullValue();
        }

        writer.WriteEndArray();
    }

    // Publishing another layer to the service moves its layer list and index high-water mark.
    private static MetadataV2Service WithoutServerMaintainedValues(MetadataV2Service service) => service with
    {
        Metadata = service.Metadata with { UpdatedAt = null },
        PublicationIds = [],
        LayerIndexHighWater = null
    };

    // An extent refresh creates the spatial and temporal records when the layer has none yet.
    private static MetadataV2Object WithoutServerMaintainedValues(MetadataV2Object resource) => resource with
    {
        Metadata = resource.Metadata with { UpdatedAt = null },
        Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with { Bbox = null },
        Temporal = (resource.Temporal ?? new MetadataV2ObjectTemporal()) with { Extent = null }
    };

    private static string ShortDigest(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}

internal class ExportException(string message) : Exception(message);

// The pointer may name the version, so the version must be kept.
internal sealed class ExportActivationUnknownException(string message) : ExportException(message);
