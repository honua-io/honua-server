// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Exports;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportActivationTests
{
    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchPointer_FailedProviderResult_RetainsUnknownVersionOrRecoversActiveVersion(bool activated)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(UploadResult.CreateFailure("A transport failure does not prove rejection."));
        var run = new ExportVersionRun("test", "version", "capture", DateTimeOffset.UtcNow);
        var pointer = new ExportPointer(run.ExportId, run.Version, "version/collection.json", DateTimeOffset.UtcNow);
        storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(activated
                ? new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(pointer, ExportVersionJsonContext.Default.ExportPointer))
                : null));
        var store = ExportStore.Create(storage, new CloudStorageOptions(), run.ExportId);

        var activate = () => TileOperationExecutionCore.SwitchPointerAsync(store, run, expectedETag: null);

        if (activated)
        {
            await activate.Should().NotThrowAsync();
        }
        else
        {
            await activate.Should().ThrowAsync<ExportActivationUnknownException>();
        }
        await storage.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("original-unpublish", null)]
    [InlineData("new-unpublish", "new-unpublish")]
    public async Task ClearUnpublished_ConcurrentReplacement_PreservesNewMarker(string storedETag, string? remainingETag)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");
        string? currentETag = storedETag;
        storage.GetMetadataAsync(store.UnpublishedKey, Arg.Any<CancellationToken>())
            .Returns(new CloudFile
            {
                FileId = store.UnpublishedKey,
                FileName = ExportStore.UnpublishedFileName,
                StoragePath = store.UnpublishedKey,
                ContentType = "application/json",
                SizeBytes = 1,
                UploadedAt = DateTimeOffset.UtcNow,
                Provider = CloudStorageProvider.Local,
                ETag = "original-unpublish"
            });
        storage.DeleteAsync(store.UnpublishedKey, Arg.Any<CancellationToken>())
            .Returns(_ => { currentETag = null; return true; });
        storage.DeleteIfMatchAsync(store.UnpublishedKey, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!string.Equals(currentETag, call.ArgAt<string>(1), StringComparison.Ordinal))
                {
                    return false;
                }

                currentETag = null;
                return true;
            });

        await ExportUnpublishGuard.TryClearUnpublishedIfUnchangedAsync(store, "original-unpublish");

        currentETag.Should().Be(remainingETag);
        await storage.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ClearUnpublished_ConditionalDeleteUnavailable_DoesNotFallBackToUnconditionalDelete()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");
        storage.DeleteIfMatchAsync(store.UnpublishedKey, "original-unpublish", Arg.Any<CancellationToken>())
            .Returns(false);

        await ExportUnpublishGuard.TryClearUnpublishedIfUnchangedAsync(store, "original-unpublish");

        await storage.Received(1).DeleteIfMatchAsync(store.UnpublishedKey, "original-unpublish", CancellationToken.None);
        await storage.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ClearUnpublished_StorageFailure_DoesNotFailCompletedActivation()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.DeleteIfMatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new IOException("Storage unavailable")));
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");

        var clear = () => ExportUnpublishGuard.TryClearUnpublishedIfUnchangedAsync(store, "original-unpublish");

        await clear.Should().NotThrowAsync();
        await storage.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task BeginOperation_UncertainReservation_DoesNotAuthorizeArtifactWrites()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(UploadResult.CreateFailure("Transport failure"));
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");
        var run = new ExportVersionRun("test", "version", "capture", DateTimeOffset.UtcNow);

        var reserve = () => store.BeginOperationAsync("operation", run, CancellationToken.None);

        await reserve.Should().ThrowAsync<ExportActivationUnknownException>();
        await storage.DidNotReceive().UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ReleaseOperationIfUnactivated_UnactivatedRun_DeletesMatchingMarkerAndAllowsRetry()
    {
        var storage = CreateConditionalStorage();
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");
        var firstRun = new ExportVersionRun("test", "v1", "cap-1", DateTimeOffset.UtcNow);
        (await store.BeginOperationAsync("op-1", firstRun, CancellationToken.None)).Should().BeNull();

        await store.ReleaseOperationIfUnactivatedAsync("op-1", firstRun, CancellationToken.None);

        var retryRun = new ExportVersionRun("test", "v2", "cap-2", DateTimeOffset.UtcNow);
        (await store.BeginOperationAsync("op-1", retryRun, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task BeginOperation_FirstAttemptKilledBeforeStoringItsVersion_LetsTheRetryReserve()
        => await AssertRetryReservesAfterKilledAttemptAsync(
            ExportStore.Create(CreateConditionalStorage(), new CloudStorageOptions(), "test"));

    [UnitTest]
    public async Task BeginOperation_AttemptKilledWhileAnotherVersionIsCurrent_LetsTheRetryReserve()
    {
        var store = ExportStore.Create(CreateConditionalStorage(), new CloudStorageOptions(), "test");
        await store.SwitchPointerAsync(
            new ExportPointer("test", "v0", "v0/collection.json", DateTimeOffset.UtcNow), expectedETag: null, CancellationToken.None);

        await AssertRetryReservesAfterKilledAttemptAsync(store);
    }

    private static async Task AssertRetryReservesAfterKilledAttemptAsync(ExportStore store)
    {
        var killed = new ExportVersionRun("test", "v1", "cap-1", DateTimeOffset.UtcNow);
        var retry = new ExportVersionRun("test", "v2", "cap-2", DateTimeOffset.UtcNow.AddMinutes(2));

        (await store.BeginOperationAsync("op-1", killed, CancellationToken.None)).Should().BeNull();

        (await store.BeginOperationAsync("op-1", retry, CancellationToken.None)).Should().BeNull();
        (await store.BeginOperationAsync("op-1", killed with { Version = "v3" }, CancellationToken.None))!
            .Version.Should().Be("v2", "the retry now holds the reservation");
    }

    [UnitTheory]
    [InlineData("recent attempt")]
    [InlineData("stored version")]
    [InlineData("current version")]
    public async Task BeginOperation_PreviousAttemptMayHaveActivatedOrStillRun_KeepsItsReservation(string evidence)
    {
        var storage = CreateConditionalStorage();
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");
        var previous = new ExportVersionRun("test", "v1", "cap-1", DateTimeOffset.UtcNow);
        await store.BeginOperationAsync("op-1", previous, CancellationToken.None);
        var stored = evidence switch
        {
            "stored version" => store.VersionKey("v1", ExportCollectionDocument.FileName),
            "current version" => store.PointerKey,
            _ => null
        };
        if (stored is not null)
        {
            using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("test", "v1", "v1/collection.json", DateTimeOffset.UtcNow),
                ExportVersionJsonContext.Default.ExportPointer));
            await storage.UploadIfMatchAsync(
                new FileUploadRequest { Content = content, FileName = "stored.json", ContentType = "application/json", ObjectKeyOverride = stored },
                null, CancellationToken.None);
        }

        var reserved = await store.BeginOperationAsync(
            "op-1",
            new ExportVersionRun("test", "v2", "cap-2", DateTimeOffset.UtcNow.AddMinutes(evidence == "recent attempt" ? 0 : 2)),
            CancellationToken.None);

        reserved!.Version.Should().Be("v1");
    }

    private static ICloudFileStorage CreateConditionalStorage() => new ConditionalObjectStore().Storage;

    private sealed class ConditionalObjectStore
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _etags = new(StringComparer.Ordinal);
        private int _counter;

        public ICloudFileStorage Storage { get; }

        public ConditionalObjectStore()
        {
            Storage = Substitute.For<ICloudFileStorage>();
            Storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => StoreIfMatch(call.ArgAt<FileUploadRequest>(0), call.ArgAt<string?>(1)));
            Storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult<Stream?>(
                    _objects.TryGetValue(call.ArgAt<string>(0), out var bytes) ? new MemoryStream(bytes) : null));
            Storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(DescribeObject(call.ArgAt<string>(0))));
            Storage.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(_objects.ContainsKey(call.ArgAt<string>(0))));
            Storage.DeleteIfMatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => DeleteIfMatch(call.ArgAt<string>(0), call.ArgAt<string>(1)));
        }

        private UploadResult StoreIfMatch(FileUploadRequest request, string? expectedETag)
        {
            var key = request.ObjectKeyOverride!;
            var current = _etags.GetValueOrDefault(key);
            if (expectedETag is null ? current is not null : current != expectedETag)
            {
                return UploadResult.CreateFailure("ETag mismatch");
            }

            using var ms = new MemoryStream();
            request.Content.CopyTo(ms);
            _objects[key] = ms.ToArray();
            _etags[key] = $"etag-{++_counter}";
            return UploadResult.CreateSuccess(DescribeObject(key)!, TimeSpan.Zero);
        }

        private CloudFile? DescribeObject(string key)
            => _objects.TryGetValue(key, out var bytes)
                ? new CloudFile
                {
                    FileId = key,
                    FileName = Path.GetFileName(key),
                    StoragePath = key,
                    ContentType = "application/json",
                    SizeBytes = bytes.Length,
                    UploadedAt = DateTimeOffset.UtcNow,
                    Provider = CloudStorageProvider.Local,
                    ETag = _etags.GetValueOrDefault(key)
                }
                : null;

        private bool DeleteIfMatch(string key, string expectedETag)
        {
            if (_etags.GetValueOrDefault(key) != expectedETag)
            {
                return false;
            }

            _etags.Remove(key);
            return _objects.Remove(key);
        }
    }

    [UnitTest]
    public async Task ReleaseOperationIfUnactivated_ActivatedOrUnknownPointer_KeepsMarker()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        var run = new ExportVersionRun("test", "v1", "cap-1", DateTimeOffset.UtcNow);
        var pointer = new ExportPointer(run.ExportId, run.Version, "v1/collection.json", DateTimeOffset.UtcNow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pointer, ExportVersionJsonContext.Default.ExportPointer);
        storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(new MemoryStream(bytes)));
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new CloudFile
            {
                FileId = call.ArgAt<string>(0),
                FileName = "op.json",
                StoragePath = call.ArgAt<string>(0),
                ContentType = "application/json",
                SizeBytes = bytes.Length,
                UploadedAt = DateTimeOffset.UtcNow,
                Provider = CloudStorageProvider.Local,
                ETag = "etag-1"
            });
        var store = ExportStore.Create(storage, new CloudStorageOptions(), "test");

        await store.ReleaseOperationIfUnactivatedAsync("op-1", run, CancellationToken.None);

        await storage.DidNotReceive().DeleteIfMatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await storage.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
