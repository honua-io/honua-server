// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Infrastructure.Services;

public sealed partial class TemporaryFileServiceTests
{
    [UnitTheory]
    [InlineData(CloudStorageProvider.Local)]
    [InlineData(CloudStorageProvider.AwsS3)]
    public async Task StoreTemporaryFileAsync_AnonymousCallersAtTheirShare_SignedInCallerStillStores(CloudStorageProvider provider)
    {
        var service = CreateQuotaService(new FakeCloudFileStorage(provider), maxFileCount: 8);
        for (var source = 1; source <= 4; source++)
        {
            await StoreAsAsync(service, AnonymousCaller(source));
        }

        var anonymous = () => StoreAsAsync(service, AnonymousCaller(5));
        var signedIn = () => StoreAsAsync(service, WorkCaller.SignedIn("reader"));

        await anonymous.Should().ThrowAsync<TemporaryStorageLimitExceededException>();
        await signedIn.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task StoreTemporaryFileAsync_OneSignedInCallerAtItsShare_AnotherStillStores()
    {
        var service = CreateQuotaService(new FakeCloudFileStorage(CloudStorageProvider.Local), maxFileCount: 4);
        var busy = () => StoreAsAsync(service, WorkCaller.SignedIn("busy"));
        await busy();
        await busy();

        await busy.Should().ThrowAsync<TemporaryStorageLimitExceededException>();
        var other = () => StoreAsAsync(service, WorkCaller.SignedIn("other"));
        await other.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task StoreTemporaryFileAsync_WithRemoteCloudStorage_ReadsEachStoredObjectOnce()
    {
        var cloudStorage = new FakeCloudFileStorage(CloudStorageProvider.AwsS3);
        cloudStorage.SeedObject($"temporary-files/{Guid.NewGuid():N}.png", [1], "image/png");
        var service = CreateQuotaService(cloudStorage, maxFileCount: 100);

        for (var store = 0; store < 5; store++)
        {
            await StoreAsAsync(service, AnonymousCaller(store));
        }

        cloudStorage.MetadataRequests.Should().NotBeEmpty().And.OnlyHaveUniqueItems();
        cloudStorage.MetadataListings.Should().Be(0);
    }

    [UnitTest]
    public async Task StoreTemporaryFileAsync_AfterARestart_TakesExpiryAndOwnersFromTheListing()
    {
        var cloudStorage = new FakeCloudFileStorage(CloudStorageProvider.AzureBlob);
        await StoreAsAsync(CreateQuotaService(cloudStorage, maxFileCount: 100), AnonymousCaller(1));

        await StoreAsAsync(CreateQuotaService(cloudStorage, maxFileCount: 100), AnonymousCaller(2));

        cloudStorage.MetadataRequests.Should().BeEmpty();
    }

    private CloudBackedTemporaryFileService CreateQuotaService(FakeCloudFileStorage cloudStorage, int maxFileCount)
        => CreateCloudAwareService(
            new TemporaryFileOptions
            {
                StorageDirectory = _storageDirectory,
                MaxFileCount = maxFileCount,
                DefaultExpiration = TimeSpan.FromMinutes(5)
            },
            cloudStorage,
            leases: new InMemoryLeaseStore());

    private static async Task StoreAsAsync(CloudBackedTemporaryFileService service, WorkCaller caller)
    {
        using var scope = WorkCaller.Begin(caller);
        await service.StoreTemporaryFileAsync([1], "image/png");
    }

    private static WorkCaller AnonymousCaller(int source) => WorkCaller.Anonymous($"203.0.113.{source}");
}
