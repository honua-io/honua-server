// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using static Honua.Server.Tests.Features.Admin.Exports.ExportCatalogTestStorage;

namespace Honua.Server.Tests.Features.Admin.Exports;

// An unreadable current.json is stored damage: the admin view says so instead of failing, the other
// Exports in the list are unaffected, and unpublishing the damaged Export still works.
public sealed class ExportCatalogUnreadablePointerTests
{
    private const string BrokenId = "broken-pointer";
    private static readonly byte[] CorruptPointer = Encoding.UTF8.GetBytes("{corrupt");

    [UnitTest]
    public async Task GetAsync_WhenPointerIsUnreadable_ReportsTheDamage()
    {
        var catalog = TwoExportCatalog();

        var export = await catalog.GetAsync(BrokenId, "http://honua", CancellationToken.None);

        export.Should().NotBeNull();
        export!.CurrentVersion.Should().BeNull();
        export.PublicUrl.Should().BeNull();
        export.NotPublicReason.Should().Be(ExportCatalog.PointerUnreadableReason);
        export.Message.Should().Be(ExportCatalog.PointerUnreadableReason);
    }

    [UnitTest]
    public async Task GetAsync_WhenOnlyAnUnreadablePointerRemains_StillDescribesTheExport()
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [$"{Prefix(BrokenId)}/current.json"] = CorruptPointer };
        var catalog = Catalog(Create(objects, []).Object, [], publicState: null);

        var export = await catalog.GetAsync(BrokenId, "http://honua", CancellationToken.None);

        export.Should().NotBeNull();
        export!.NotPublicReason.Should().Be(ExportCatalog.PointerUnreadableReason);
    }

    [UnitTest]
    public async Task ListAsync_WhenOnePointerIsUnreadable_StillListsEveryExport()
    {
        var catalog = TwoExportCatalog();

        var items = await catalog.ListAsync("http://honua", new ExportListPage(), CancellationToken.None);

        items.Select(item => item.Id).Should().BeEquivalentTo([BrokenId, SampleExportId]);
        items.Single(item => item.Id == SampleExportId).CurrentVersion.Should().Be(SampleVersion);
        items.Single(item => item.Id == SampleExportId).Message.Should().BeNull();
        items.Single(item => item.Id == BrokenId).NotPublicReason.Should().Be(ExportCatalog.PointerUnreadableReason);
    }

    [UnitTheory]
    [InlineData(PointerRemoval.Removed)]
    [InlineData(PointerRemoval.AlreadyAbsent)]
    [InlineData(PointerRemoval.StillPresent)]
    public async Task UnpublishAsync_WhenPointerIsUnreadable_FencesTheSourceAndChecksRemoval(PointerRemoval removal)
    {
        var prefix = Prefix(SampleExportId);
        var collectionKey = $"{prefix}/{SampleVersion}/collection.json";
        var storage = Create(
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [$"{prefix}/current.json"] = CorruptPointer,
                [collectionKey] = SampleCollection()
            },
            [collectionKey]);
        var uploads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        storage.Setup(s => s.UploadAsync(It.IsAny<FileUploadRequest>(), It.IsAny<CancellationToken>()))
            .Callback<FileUploadRequest, CancellationToken>((request, _) => uploads[request.ObjectKeyOverride!] = ReadAll(request.Content))
            .ReturnsAsync(UploadResult.CreateSuccess(new CloudFile
            {
                FileId = $"{prefix}/unpublished.json",
                FileName = "unpublished.json",
                StoragePath = $"{prefix}/unpublished.json",
                ContentType = "application/json",
                SizeBytes = 1,
                UploadedAt = DateTimeOffset.UnixEpoch,
                Provider = CloudStorageProvider.AwsS3
            }));
        storage.Setup(s => s.DeleteAsync($"{prefix}/current.json", It.IsAny<CancellationToken>())).ReturnsAsync(removal == PointerRemoval.Removed);
        storage.Setup(s => s.ExistsAsync($"{prefix}/current.json", It.IsAny<CancellationToken>())).ReturnsAsync(removal == PointerRemoval.StillPresent);
        var catalog = Catalog(storage.Object, [], publicState: null);

        var removed = await catalog.UnpublishAsync(SampleExportId, CancellationToken.None);

        removed.Should().Be(removal != PointerRemoval.StillPresent);
        uploads.Keys.Should().Equal($"{prefix}/unpublished.json");
        var marker = JsonSerializer.Deserialize(uploads[$"{prefix}/unpublished.json"], ExportVersionJsonContext.Default.ExportUnpublishedMarker);
        marker!.ServiceId.Should().Be("maui-parcels");
        marker.LayerId.Should().Be("parcels");
        storage.Verify(s => s.DeleteAsync($"{prefix}/current.json", It.IsAny<CancellationToken>()), Times.Once);
    }

    [UnitTheory]
    [InlineData(PointerRemoval.StillPresent)]
    [InlineData(PointerRemoval.TemporarilyUnavailable)]
    public async Task DeleteAsync_WhenPointerRemovalFails_ReturnsServiceUnavailableWithRetryMessage(PointerRemoval removal)
    {
        var key = $"{Prefix(BrokenId)}/current.json";
        var storage = Create(new Dictionary<string, byte[]>(StringComparer.Ordinal) { [key] = CorruptPointer }, []);
        storage.Setup(s => s.UploadAsync(It.IsAny<FileUploadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadResult.CreateSuccess(new CloudFile
            {
                FileId = $"{Prefix(BrokenId)}/unpublished.json",
                FileName = "unpublished.json",
                StoragePath = $"{Prefix(BrokenId)}/unpublished.json",
                ContentType = "application/json",
                SizeBytes = 1,
                UploadedAt = DateTimeOffset.UnixEpoch,
                Provider = CloudStorageProvider.AwsS3
            }));
        var delete = storage.Setup(s => s.DeleteAsync(key, It.IsAny<CancellationToken>()));
        if (removal == PointerRemoval.TemporarilyUnavailable)
        {
            delete.ThrowsAsync(new AmazonS3Exception("Storage temporarily unavailable")
            {
                StatusCode = HttpStatusCode.ServiceUnavailable
            });
        }
        else
        {
            delete.ReturnsAsync(false);
            storage.Setup(s => s.ExistsAsync(key, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        }
        using var services = new ServiceCollection()
            .AddSingleton(Catalog(storage.Object, [], publicState: null))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var result = await ExportAdminEndpoints.DeleteAsync(BrokenId, context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        result.Should().BeAssignableTo<IValueHttpResult>().Which.Value.Should()
            .BeOfType<ApiResponse<object>>().Which.Message.Should().Contain("retry unpublishing");
    }

    public enum PointerRemoval
    {
        Removed,
        AlreadyAbsent,
        StillPresent,
        TemporarilyUnavailable
    }

    private static byte[] ReadAll(Stream content)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        return copy.ToArray();
    }

    private static ExportCatalog TwoExportCatalog()
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"{Prefix(SampleExportId)}/current.json"] = Pointer(SampleExportId, SampleVersion),
            [$"{Prefix(SampleExportId)}/{SampleVersion}/collection.json"] = SampleCollection(),
            [$"{Prefix(BrokenId)}/current.json"] = CorruptPointer
        };
        return Catalog(Create(objects, []).Object, [CompletedJob(SampleExportId), CompletedJob(BrokenId)], publicState: null);
    }

    private static TileOperationProgress CompletedJob(string exportId) => new()
    {
        JobId = $"tile-job-{exportId}",
        Operation = TileCacheExecutionSpecBuilder.ExportOperation,
        Status = OperationStatus.Completed,
        ExportId = exportId,
        PublishedExportVersion = new PublishedExportVersion(exportId, SampleVersion, "capture", "collection", "pointer")
    };
}
