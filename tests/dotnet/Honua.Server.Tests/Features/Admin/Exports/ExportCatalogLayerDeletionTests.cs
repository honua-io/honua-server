// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using Moq;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed class ExportCatalogLayerDeletionTests
{
    private const string ServiceId = "svc-parcels";
    private const string DatasetId = "res-parcels";
    private const string DeletedPublicationId = "pub-layer-1";
    private const string SiblingPublicationId = "pub-layer-2";
    private const string StoredVersion = "20261225T120000Z";

    [UnitTest]
    public async Task UnpublishDeletedSourcesAsync_WithSiblingLayerOnSameDataset_UnpublishesOnlyDeletedLayerExport()
    {
        var storage = new FakePublicStorage();
        var options = new CloudStorageOptions();
        var deletedPointer = SeedExport(new SeedExportRequest { Storage = storage, Options = options, ExportId = "export-layer-1", PublicationId = DeletedPublicationId });
        var siblingPointer = SeedExport(new SeedExportRequest { Storage = storage, Options = options, ExportId = "export-layer-2", PublicationId = SiblingPublicationId });
        var catalog = CreateCatalog(storage, options);

        var unpublished = await catalog.UnpublishDeletedSourcesAsync(
            [new ExportSourceLayer(ServiceId, DatasetId) { PublicationId = DeletedPublicationId }],
            CancellationToken.None);

        unpublished.Should().Equal("export-layer-1");
        storage.Objects.Should().NotContainKey(deletedPointer);
        storage.Objects.Should().ContainKey(siblingPointer);
    }

    [UnitTest]
    public async Task UnpublishDeletedSourcesAsync_WithoutPublicationIdOnDeletedSource_UnpublishesAllMatchingDatasetExports()
    {
        var storage = new FakePublicStorage();
        var options = new CloudStorageOptions();
        var firstPointer = SeedExport(new SeedExportRequest { Storage = storage, Options = options, ExportId = "export-layer-1", PublicationId = DeletedPublicationId });
        var secondPointer = SeedExport(new SeedExportRequest { Storage = storage, Options = options, ExportId = "export-layer-2", PublicationId = SiblingPublicationId });
        var catalog = CreateCatalog(storage, options);

        var unpublished = await catalog.UnpublishDeletedSourcesAsync(
            [new ExportSourceLayer(ServiceId, DatasetId)],
            CancellationToken.None);

        unpublished.Should().BeEquivalentTo("export-layer-1", "export-layer-2");
        storage.Objects.Should().NotContainKey(firstPointer);
        storage.Objects.Should().NotContainKey(secondPointer);
    }

    [UnitTest]
    public async Task UnpublishDeletedSourcesAsync_WithLegacyArchiveMissingPublicationId_UnpublishesMatchingExport()
    {
        var storage = new FakePublicStorage();
        var options = new CloudStorageOptions();
        var pointer = SeedExport(new SeedExportRequest { Storage = storage, Options = options, ExportId = "export-legacy" });
        var catalog = CreateCatalog(storage, options);

        var unpublished = await catalog.UnpublishDeletedSourcesAsync(
            [new ExportSourceLayer(ServiceId, DatasetId) { PublicationId = DeletedPublicationId }],
            CancellationToken.None);

        unpublished.Should().Equal("export-legacy");
        storage.Objects.Should().NotContainKey(pointer);
    }

    private static string SeedExport(SeedExportRequest request)
    {
        var store = ExportStore.Create(request.Storage.Storage.Object, request.Options, request.ExportId);
        var pointer = new ExportPointer(request.ExportId, StoredVersion, $"{StoredVersion}/{ExportCollectionDocument.FileName}", DateTimeOffset.UtcNow);
        request.Storage.Objects[store.PointerKey] = JsonSerializer.SerializeToUtf8Bytes(pointer, ExportVersionJsonContext.Default.ExportPointer);

        var version = CreateVersion(request.ExportId);
        var collection = ExportCollectionDocument.Write(version, new ExportCollectionMetadata(null, "CC0-1.0"));
        request.Storage.Objects[store.VersionKey(StoredVersion, ExportCollectionDocument.FileName)] = Encoding.UTF8.GetBytes(collection.ToJsonString());

        var archiveKey = store.VersionKey(StoredVersion, version.Artifacts.Pmtiles.Href);
        request.Storage.Objects[archiveKey] = [1, 2, 3];
        if (request.PublicationId is not null)
        {
            request.Storage.Metadata[archiveKey] = ImmutableDictionary<string, string>.Empty
                .Add(PMTilesProxySourceResolver.PublicationIdMetadataKey, request.PublicationId);
        }

        return store.PointerKey;
    }

    private sealed class SeedExportRequest
    {
        public required FakePublicStorage Storage { get; init; }
        public required CloudStorageOptions Options { get; init; }
        public required string ExportId { get; init; }
        public string? PublicationId { get; init; }
    }

    private static ExportVersion CreateVersion(string exportId) => new()
    {
        ExportId = exportId,
        Version = StoredVersion,
        Title = exportId,
        PublishedAt = DateTimeOffset.UtcNow,
        SourceLayer = new ExportSourceLayer(ServiceId, DatasetId),
        Capture = new ExportCapture("cap-1", DateTimeOffset.UtcNow, "rev-1", 10),
        Bounds = [-122, 37, -121, 38],
        Crs = new ExportCrs("EPSG:4326", "OGC:CRS84"),
        Fields = [new ExportVersionField("objectid", "integer", true)],
        Identity = new ExportIdentity("objectid", "objectid", "objectid"),
        Geometry = new ExportGeometry("geometry", "wkb", ["Polygon"]),
        Artifacts = new ExportArtifacts(
            new PmtilesExportArtifact
            {
                Href = $"{exportId}.pmtiles",
                Bytes = 3,
                Sha256 = "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81",
                CaptureId = "cap-1",
                Fields = ["objectid"],
                VectorLayer = "layer",
                Minzoom = 0,
                Maxzoom = 10
            },
            new GeoparquetExportArtifact
            {
                Href = $"{exportId}.parquet",
                Bytes = 3,
                Sha256 = "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81",
                CaptureId = "cap-1",
                Fields = ["objectid"]
            }),
        Validation = new ExportValidation(ExportValidation.Passed, DateTimeOffset.UtcNow, [])
    };

    private static ExportCatalog CreateCatalog(FakePublicStorage storage, CloudStorageOptions options)
    {
        var jobs = new Mock<ITileCacheJobService>();
        jobs.Setup(service => service.ListAsync(TileOperationListScope.All, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return new ExportCatalog(new ExportCatalogDependencies
        {
            Storage = storage.Storage.Object,
            Options = Options.Create(options),
            Jobs = jobs.Object
        });
    }
}
