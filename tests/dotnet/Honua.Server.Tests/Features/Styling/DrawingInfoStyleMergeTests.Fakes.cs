// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Tests.Features.Styling;

public sealed partial class DrawingInfoStyleMergeTests
{
    private sealed class InMemoryLayerStyleCatalog(string initialJson, int version) : ILayerStyleCatalog
    {
        public string? StoredMapLibreJson { get; private set; } = initialJson;
        public int StoredVersion { get; private set; } = version;
        public int? LastConditionalVersion { get; private set; }

        public Task<LayerStyleDefinition?> GetLayerStyleAsync(int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<LayerStyleDefinition?>(new LayerStyleDefinition
            {
                LayerId = layerId,
                MapLibreStyleJson = StoredMapLibreJson,
                StyleVersion = StoredVersion,
            });

        public Task<int?> GetLayerStyleWriteVersionAsync(int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(StoredVersion);

        public Task<LayerStyleDefinition?> SetMapLibreStyleAsync(int layerId, string mapLibreStyleJson, string? revisedBy = null, string? changeSummary = null, CancellationToken cancellationToken = default)
        {
            StoredMapLibreJson = mapLibreStyleJson;
            StoredVersion++;
            return GetLayerStyleAsync(layerId, cancellationToken);
        }

        public Task<LayerStyleDefinition?> SetStyleAsync(int layerId, string mapLibreStyleJson, string drawingInfoJson, string? revisedBy = null, string? changeSummary = null, CancellationToken cancellationToken = default)
        {
            StoredMapLibreJson = mapLibreStyleJson;
            StoredVersion++;
            return GetLayerStyleAsync(layerId, cancellationToken);
        }

        public Task<LayerStyleDefinition?> SetStyleIfVersionAsync(int layerId, ConditionalStyleWrite write, CancellationToken cancellationToken = default)
        {
            LastConditionalVersion = write.ExpectedVersion;
            if (write.ExpectedVersion != StoredVersion)
            {
                return Task.FromResult<LayerStyleDefinition?>(null);
            }

            StoredMapLibreJson = write.MapLibreStyleJson;
            StoredVersion++;
            return GetLayerStyleAsync(layerId, cancellationToken);
        }

        public Task<LayerStyleDefinition?> SetDrawingInfoAsync(int layerId, string drawingInfoJson, CancellationToken cancellationToken = default)
            => GetLayerStyleAsync(layerId, cancellationToken);
    }

    private sealed class InMemoryCatalogStyleStore(string styleId, string initialJson, int version) : IStyleCatalog
    {
        public string StoredMapLibreJson { get; private set; } = initialJson;
        public int StoredVersion { get; private set; } = version;
        public int? LastExpectedVersion { get; private set; }

        public Task<StyleCatalogRecord?> GetStyleAsync(string styleId1, CancellationToken cancellationToken = default)
            => Task.FromResult(styleId1 == styleId ? new StyleCatalogRecord { StyleId = styleId, MapLibreStyleJson = StoredMapLibreJson, StyleVersion = StoredVersion } : null);

        public Task<IReadOnlyList<StyleCatalogRecord>> ListStylesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StyleCatalogRecord>>([new StyleCatalogRecord { StyleId = styleId, MapLibreStyleJson = StoredMapLibreJson, StyleVersion = StoredVersion }]);

        public Task<IReadOnlyList<StyleCatalogRecord>> GetStylesForLayerAsync(int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StyleCatalogRecord>>([]);

        public Task<IReadOnlyList<StyleLayerAssociation>> ListAssociationsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<StyleLayerAssociation>>([]);

        public Task<StyleCatalogRecord?> CreateStyleAsync(string id, string mapLibreStyleJson, string? title = null, string? description = null, string? drawingInfoJson = null, string? revisedBy = null, string? changeSummary = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<StyleCatalogRecord> UpsertStyleAsync(string id, string mapLibreStyleJson, string? title = null, string? description = null, string? drawingInfoJson = null, string? revisedBy = null, string? changeSummary = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<StyleCatalogRecord?> UpdateStyleAsync(string id, string mapLibreStyleJson, string? title = null, string? description = null, string? drawingInfoJson = null, string? revisedBy = null, string? changeSummary = null, CancellationToken cancellationToken = default)
        {
            StoredMapLibreJson = mapLibreStyleJson;
            StoredVersion++;
            return GetStyleAsync(id, cancellationToken);
        }

        public Task<StyleCatalogRecord?> UpdateStyleIfVersionAsync(string id, ConditionalStyleWrite write, CancellationToken cancellationToken = default)
        {
            LastExpectedVersion = write.ExpectedVersion;
            if (write.ExpectedVersion != StoredVersion)
            {
                return Task.FromResult<StyleCatalogRecord?>(null);
            }

            StoredMapLibreJson = write.MapLibreStyleJson;
            StoredVersion++;
            return GetStyleAsync(id, cancellationToken);
        }

        public Task<StyleCatalogDeleteResult> DeleteStyleAsync(string id, int? protectedLayerId = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<StyleCatalogRecord?> AssociatePrimaryLayerAsync(int layerId, string id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> AssociateLayerAsync(int layerId, string id, int ordinal = 0, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
