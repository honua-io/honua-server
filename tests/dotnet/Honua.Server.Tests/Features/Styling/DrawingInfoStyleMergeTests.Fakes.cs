// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using NSubstitute;

namespace Honua.Server.Tests.Features.Styling;

public sealed partial class DrawingInfoStyleMergeTests
{
    private sealed class InMemoryLayerStyleCatalog
    {
        public InMemoryLayerStyleCatalog(string initialJson, int version)
        {
            StoredMapLibreJson = initialJson;
            StoredVersion = version;
            Catalog = Substitute.For<ILayerStyleCatalog>();
            Catalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => Snapshot(call.ArgAt<int>(0)));
            Catalog.GetLayerStyleWriteVersionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<int?>(StoredVersion));
            Catalog.SetStyleAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => Save(call.ArgAt<int>(0), call.ArgAt<string>(1)));
            Catalog.SetStyleIfVersionAsync(Arg.Any<int>(), Arg.Any<ConditionalStyleWrite>(), Arg.Any<CancellationToken>())
                .Returns(call => SaveConditional(call.ArgAt<int>(0), call.ArgAt<ConditionalStyleWrite>(1)));
        }

        public ILayerStyleCatalog Catalog { get; }

        public string? StoredMapLibreJson { get; private set; }

        public int StoredVersion { get; private set; }

        public int? LastConditionalVersion { get; private set; }

        private Task<LayerStyleDefinition?> Snapshot(int layerId)
            => Task.FromResult<LayerStyleDefinition?>(new LayerStyleDefinition
            {
                LayerId = layerId,
                MapLibreStyleJson = StoredMapLibreJson,
                StyleVersion = StoredVersion,
            });

        private Task<LayerStyleDefinition?> Save(int layerId, string json)
        {
            StoredMapLibreJson = json;
            StoredVersion++;
            return Snapshot(layerId);
        }

        private Task<LayerStyleDefinition?> SaveConditional(int layerId, ConditionalStyleWrite write)
        {
            LastConditionalVersion = write.ExpectedVersion;
            return write.ExpectedVersion != StoredVersion
                ? Task.FromResult<LayerStyleDefinition?>(null)
                : Save(layerId, write.MapLibreStyleJson);
        }
    }

    private sealed class InMemoryCatalogStyleStore
    {
        public InMemoryCatalogStyleStore(string styleId, string initialJson, int version)
        {
            StoredMapLibreJson = initialJson;
            StoredVersion = version;
            Catalog = Substitute.For<IStyleCatalog>();
            Catalog.GetStyleAsync(styleId, Arg.Any<CancellationToken>())
                .Returns(_ => Record(styleId));
            Catalog.ListStylesAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<StyleCatalogRecord>>([new StyleCatalogRecord { StyleId = styleId, MapLibreStyleJson = StoredMapLibreJson, StyleVersion = StoredVersion }]));
            Catalog.ListAssociationsAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<StyleLayerAssociation>>([]));
            Catalog.UpdateStyleAsync(styleId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => Save(styleId, call.ArgAt<string>(1)));
            Catalog.UpdateStyleIfVersionAsync(styleId, Arg.Any<ConditionalStyleWrite>(), Arg.Any<CancellationToken>())
                .Returns(call => SaveConditional(styleId, call.ArgAt<ConditionalStyleWrite>(1)));
        }

        public IStyleCatalog Catalog { get; }

        public string StoredMapLibreJson { get; private set; }

        public int StoredVersion { get; private set; }

        public int? LastExpectedVersion { get; private set; }

        private Task<StyleCatalogRecord?> Record(string styleId)
            => Task.FromResult<StyleCatalogRecord?>(new StyleCatalogRecord
            {
                StyleId = styleId,
                MapLibreStyleJson = StoredMapLibreJson,
                StyleVersion = StoredVersion,
            });

        private Task<StyleCatalogRecord?> Save(string styleId, string json)
        {
            StoredMapLibreJson = json;
            StoredVersion++;
            return Record(styleId);
        }

        private Task<StyleCatalogRecord?> SaveConditional(string styleId, ConditionalStyleWrite write)
        {
            LastExpectedVersion = write.ExpectedVersion;
            return write.ExpectedVersion != StoredVersion
                ? Task.FromResult<StyleCatalogRecord?>(null)
                : Save(styleId, write.MapLibreStyleJson);
        }
    }
}
