// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit;
using Microsoft.Extensions.Options;
using Moq;

namespace Honua.Server.Tests.Features.Admin.Exports;

// Dictionary-backed export storage and catalog wiring shared by the ExportCatalog tests.
internal static class ExportCatalogTestStorage
{
    internal const string SampleExportId = "maui-county-parcels";
    internal const string SampleVersion = "20261113T062701Z";

    internal static string Prefix(string exportId)
    {
        var root = PMTilesPublishKeyRoot.Resolve(new CloudStorageOptions());
        return string.IsNullOrEmpty(root) ? $"exports/{exportId}" : $"{root}/exports/{exportId}";
    }

    internal static byte[] Pointer(string exportId, string version) => JsonSerializer.SerializeToUtf8Bytes(
        new ExportPointer(exportId, version, $"{version}/collection.json", DateTimeOffset.UtcNow),
        ExportVersionJsonContext.Default.ExportPointer);

    internal static byte[] SampleCollection() => Encoding.UTF8.GetBytes(File.ReadAllText(
        RepositoryPaths.Resolve("docs", "gis", "schemas", "export-collection.v1", "maui-county-parcels.json")));

    // Objects are served by key; listedKeys are what a storage listing returns.
    internal static Mock<ICloudFileStorage> Create(IReadOnlyDictionary<string, byte[]> objects, IReadOnlyList<string> listedKeys)
    {
        IReadOnlyList<CloudFile> listed = listedKeys.Select(ListedFile).ToList();
        var storage = new Mock<ICloudFileStorage>();
        storage.Setup(s => s.ListFilesAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(listed);
        storage.Setup(s => s.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) =>
                objects.TryGetValue(key, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
        return storage;
    }

    private static CloudFile ListedFile(string key) => new()
    {
        FileId = key,
        FileName = Path.GetFileName(key),
        StoragePath = key,
        ContentType = "application/json",
        SizeBytes = 1,
        UploadedAt = DateTimeOffset.UnixEpoch,
        Provider = CloudStorageProvider.AwsS3
    };

    internal static ExportCatalog Catalog(
        ICloudFileStorage storage, IReadOnlyList<TileOperationProgress> exportJobs, IPublicExportStateStore? publicState)
    {
        var jobs = new Mock<ITileCacheJobService>();
        jobs.Setup(j => j.ListAsync(It.IsAny<TileOperationListScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(exportJobs);
        return new ExportCatalog(new ExportCatalogDependencies
        {
            Storage = storage,
            Options = Options.Create(new CloudStorageOptions()),
            Jobs = jobs.Object,
            PublicState = publicState
        });
    }
}
