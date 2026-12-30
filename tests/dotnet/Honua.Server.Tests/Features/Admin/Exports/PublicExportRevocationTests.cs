// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.SharedCaching;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using DomainAccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed class PublicExportRevocationTests
{
    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenLayerRestrictedByServiceName_DeletesObjectsRewritesCatalogInvalidatesAndCompletes()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });

        // ServiceSettingsEndpoints passes service.Metadata.Name and layerIndex, not Metadata.Id / StorageLayerId.
        await harness.Service.OnAdministrativeAccessChangeAsync("parcels-svc", [0], CancellationToken.None);

        harness.PublicStorage.Objects.Keys.Where(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal))
            .Should().BeEmpty();
        var catalog = JsonNode.Parse(harness.PublicStorage.Objects["data/catalog.json"])!.AsObject();
        catalog["links"]!.AsArray().Select(n => n!["href"]!.GetValue<string>())
            .Should().NotContain(href => href.Contains("parcels", StringComparison.Ordinal));
        catalog["links"]!.AsArray().Select(n => n!["href"]!.GetValue<string>())
            .Should().Contain("./publications/roads/v1/collection.json");

        harness.InvalidationRequests.Should().ContainSingle();
        harness.InvalidationRequests[0].Should().BeEquivalentTo(["/data/publications/parcels/*", "/data/catalog.json"]);
        harness.PollReceipts.Should().ContainSingle(r => r.ResourceId == "E123DIST" && r.InvalidationId == "INV-1");
        harness.StateStore.Revocations.Values.Should().ContainSingle(r => r.State == PublicExportRevocationState.Completed);
        harness.FailureNotices.Should().BeEmpty();
    }

    [UnitTest]
    public async Task CrashBetweenDeleteAndInvalidation_RestartResumesAndCreatesExactlyOneInvalidation()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });
        var crashed = new PublicExportRevocationRecord
        {
            RevocationId = "rev-crash-1",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-101",
            State = PublicExportRevocationState.ObjectsDeleted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await harness.StateStore.SaveRevocationAsync(crashed, CancellationToken.None);
        await harness.StateStore.DeletePromotedAsync("parcels", CancellationToken.None);

        await harness.Service.ResumePendingAsync(CancellationToken.None);

        harness.InvalidationRequests.Should().ContainSingle();
        harness.PollReceipts.Should().ContainSingle(r => r.InvalidationId == "INV-1");
        harness.StateStore.Revocations["rev-crash-1"].State.Should().Be(PublicExportRevocationState.Completed);
    }

    [UnitTest]
    public async Task CrashAfterInvalidationCreated_RestartPollsSameIdWithoutSecondInvalidation()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });
        var crashed = new PublicExportRevocationRecord
        {
            RevocationId = "rev-crash-2",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-102",
            State = PublicExportRevocationState.InvalidationCreated,
            InvalidationId = "INV-EXISTING",
            DistributionId = "E123DIST",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await harness.StateStore.SaveRevocationAsync(crashed, CancellationToken.None);

        await harness.Service.ResumePendingAsync(CancellationToken.None);

        harness.InvalidationRequests.Should().BeEmpty();
        harness.PollReceipts.Should().ContainSingle(r => r.ResourceId == "E123DIST" && r.InvalidationId == "INV-EXISTING");
        harness.StateStore.Revocations["rev-crash-2"].State.Should().Be(PublicExportRevocationState.Completed);
    }

    [UnitTest]
    public async Task RequestRevocation_WhenPendingRecordPassedDeleteAndExportWasPromotedAgain_DeletesTheNewCopy()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = false,
            InvalidationOutcomes = [new CdnInvalidationResult(CdnInvalidationOutcome.Failed, "Throttled")]
        });
        var stalled = new PublicExportRevocationRecord
        {
            RevocationId = "rev-stalled",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-first",
            State = PublicExportRevocationState.CatalogRewritten,
            AttemptCount = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await harness.StateStore.SaveRevocationAsync(stalled, CancellationToken.None);

        await harness.Service.RequestRevocationAsync(
            new PublicExportRevocationRequest("parcels", PublicExportRevocationService.ReasonAccessRestricted, "chg-second"),
            CancellationToken.None);

        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task InvalidationFailure_PostsOpsNoticeAndRetriesToCompletion()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = false,
            InvalidationOutcomes =
            [
                new CdnInvalidationResult(CdnInvalidationOutcome.Failed, "Throttled"),
                new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "INV-RETRY")
            ]
        });

        var first = await harness.Service.RevokeUnpublishedAsync("parcels", "chg-unpub", CancellationToken.None);

        first.State.Should().Be(PublicExportRevocationState.CatalogRewritten);
        first.AttemptCount.Should().Be(1);
        first.NextAttemptAt.Should().NotBeNull();
        harness.FailureNotices.Should().ContainSingle(n => n.Detail.Contains("Failed"));

        await harness.StateStore.SaveRevocationAsync(first with { NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, CancellationToken.None);
        await harness.Service.ResumePendingAsync(CancellationToken.None);

        harness.StateStore.Revocations[first.RevocationId].State.Should().Be(PublicExportRevocationState.Completed);
        harness.PollReceipts.Should().ContainSingle(r => r.InvalidationId == "INV-RETRY");
    }

    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenLayerUnpublishedFromService_RevokesExport()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            IncludeParcelsPublication = false
        });

        await harness.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        harness.PublicStorage.Objects.Keys.Where(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal))
            .Should().BeEmpty();
        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" && r.State == PublicExportRevocationState.Completed);
        harness.StateStore.Promoted.Keys.Should().Equal("roads");
    }

    [UnitTest]
    public async Task UnpublishPath_DeletesPublicObjectsRewritesCatalogAndCompletes()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = true });

        var result = await harness.Service.RevokeUnpublishedAsync("parcels", "chg-del", CancellationToken.None);

        result.Reason.Should().Be(PublicExportRevocationService.ReasonUnpublished);
        result.State.Should().Be(PublicExportRevocationState.Completed);
        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        harness.InvalidationRequests.Should().ContainSingle();
    }

    [UnitTest]
    public async Task HostedService_StartupSweepWithTenancyEnabled_RevokesPromotedExports()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            MultiTenancyEnabled = true
        });
        using var hosted = harness.CreateHostedService();

        var keepRunning = await hosted.RunCycleAsync(CancellationToken.None);

        keepRunning.Should().BeTrue();
        harness.StateStore.Promoted.Should().BeEmpty();
        harness.PublicStorage.Objects.Keys.Where(k => k.StartsWith("data/publications/", StringComparison.Ordinal))
            .Should().BeEmpty();
        harness.StateStore.Revocations.Values.Should().HaveCount(2)
            .And.OnlyContain(r => r.State == PublicExportRevocationState.Completed);
    }

    [UnitTest]
    public async Task HostedService_WhenFirstEligibilitySweepThrows_NextTickRetriesAndRevokesExport()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = false,
            GraphFailuresBeforeSuccess = 1
        });
        using var hosted = harness.CreateHostedService();

        // First tick hits transient metadata error during eligibility sweep and does not mark sweep complete.
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        harness.StateStore.Promoted.Keys.Should().Contain("parcels");

        // Next tick retries immediately without waiting for the 5-minute interval and revokes the restricted export.
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        harness.StateStore.Promoted.Keys.Should().Equal("roads");
        harness.PublicStorage.Objects.Keys.Where(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal))
            .Should().BeEmpty();
        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" && r.State == PublicExportRevocationState.Completed);
    }

    [UnitTest]
    public async Task HostedService_WhenOneExportUnpublishCheckFails_WaitsForNextScheduledSweep()
    {
        var storage = new Mock<ICloudFileStorage>();
        storage.Setup(s => s.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("unreadable pointer"));
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            PrivateStorage = storage.Object
        });
        using var hosted = harness.CreateHostedService();

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        var readsAfterFirstSweep = storage.Invocations.Count;
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();

        readsAfterFirstSweep.Should().BeGreaterThan(0);
        storage.Invocations.Count.Should().Be(readsAfterFirstSweep, "the next tick must not repeat the whole sweep");
        harness.StateStore.Promoted.Keys.Should().BeEquivalentTo(["parcels", "roads"]);
    }

    [UnitTest]
    public void ExportLogEvents_HaveDistinctEventIds()
    {
        var exportsNamespace = typeof(PublicExportRevocationService).Namespace;
        var eventIds = typeof(PublicExportRevocationService).Assembly.GetTypes()
            .Where(type => type.Namespace == exportsNamespace)
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => method.GetCustomAttribute<LoggerMessageAttribute>())
            .OfType<LoggerMessageAttribute>()
            .Select(attribute => attribute.EventId)
            .ToList();

        eventIds.Should().NotBeEmpty().And.OnlyHaveUniqueItems();
    }

    [UnitTest]
    public async Task CloudStorageStateStore_WhenListingReachesPageLimit_FailsClosed()
    {
        var fullPage = Enumerable.Range(0, CloudStoragePublicExportStateStore.MaxStateRecords)
            .Select(i => new CloudFile
            {
                FileId = $"exports/_public/promoted/pub-{i}.json",
                FileName = $"pub-{i}.json",
                StoragePath = $"exports/_public/promoted/pub-{i}.json",
                ContentType = "application/json",
                SizeBytes = 10,
                UploadedAt = DateTimeOffset.UtcNow,
                Provider = CloudStorageProvider.AwsS3
            })
            .ToArray();
        var storage = new Mock<ICloudFileStorage>();
        storage.Setup(s => s.ListFilesAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(fullPage);
        var store = new CloudStoragePublicExportStateStore(storage.Object, Options.Create(new CloudStorageOptions()));

        var listPromoted = () => store.ListPromotedAsync(CancellationToken.None);
        var listRevocations = () => store.ListPendingRevocationsAsync(CancellationToken.None);

        await listPromoted.Should().ThrowAsync<InvalidOperationException>().WithMessage("*listing limit*");
        await listRevocations.Should().ThrowAsync<InvalidOperationException>().WithMessage("*listing limit*");
    }

    [UnitTheory]
    [InlineData(null, null)]
    [InlineData("honua", null)]
    [InlineData("honua", "pmtiles")]
    [InlineData("tenants/acme", "pmtiles")]
    public async Task ListedRecords_UnderAnyKeyPrefix_AreTheSavedOnes(string? providerPrefix, string? publishPrefix)
    {
        var store = CreateStateStore(new FakePublicStorage(keyPrefix: providerPrefix), providerPrefix, publishPrefix);
        await store.SavePromotedAsync(PromotedParcels(), CancellationToken.None);
        await store.SaveRevocationAsync(PendingParcelsRevocation(), CancellationToken.None);

        (await store.ListPromotedAsync(CancellationToken.None))
            .Should().ContainSingle(record => record.PublicationId == "parcels");
        (await store.ListPendingRevocationsAsync(CancellationToken.None))
            .Should().ContainSingle(record => record.RevocationId == "rev-parcels");
    }

    [UnitTest]
    public async Task SweepEligibility_UnderAProviderKeyPrefix_DeletesThePublicCopyOfARestrictedLayer()
    {
        var store = CreateStateStore(new FakePublicStorage(keyPrefix: "honua"), "honua", "pmtiles");
        await store.SavePromotedAsync(PromotedParcels(), CancellationToken.None);
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false, StateStoreOverride = store });

        await harness.Service.SweepEligibilityAsync(CancellationToken.None);

        harness.PublicStorage.Objects.Keys.Should()
            .NotContain(key => key.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        (await store.ListPromotedAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task ResumePending_UnderAProviderKeyPrefix_FinishesAnInterruptedRevocation()
    {
        var store = CreateStateStore(new FakePublicStorage(keyPrefix: "honua"), "honua", "pmtiles");
        await store.SaveRevocationAsync(PendingParcelsRevocation(), CancellationToken.None);
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false, StateStoreOverride = store });

        await harness.Service.ResumePendingAsync(CancellationToken.None);

        (await store.GetRevocationAsync("rev-parcels", CancellationToken.None))!
            .State.Should().Be(PublicExportRevocationState.Completed);
        harness.PublicStorage.Objects.Keys.Should()
            .NotContain(key => key.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
    }

    private static CloudStoragePublicExportStateStore CreateStateStore(
        FakePublicStorage storage, string? providerPrefix, string? publishPrefix)
        => new(storage.Storage.Object, Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { KeyPrefix = providerPrefix },
            PMTilesPublish = new PMTilesPublishOptions { KeyPrefix = publishPrefix ?? string.Empty }
        }));

    private static PromotedExportRecord PromotedParcels()
        => new()
        {
            PublicationId = "parcels",
            Version = "v1",
            ServiceId = "svc-parcels",
            ResourceId = "res-parcels",
            Title = "Parcels",
            CollectionUrl = "https://cdn.example.test/data/publications/parcels/v1/collection.json",
            CatalogUrl = "https://cdn.example.test/data/catalog.json"
        };

    private static PublicExportRevocationRecord PendingParcelsRevocation()
        => new()
        {
            RevocationId = "rev-parcels",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-parcels"
        };

    [UnitTest]
    public async Task ExportCatalogUnpublish_WhenPromoted_CreatesRevocationRecordAndDeletesPublicObjects()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = true });
        var privateStorage = new Mock<ICloudFileStorage>();
        privateStorage.Setup(s => s.ListFilesAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        privateStorage.Setup(s => s.UploadAsync(It.IsAny<FileUploadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UploadResult { Success = true });
        privateStorage.Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var jobs = new Mock<ITileCacheJobService>();
        var catalog = new ExportCatalog(new ExportCatalogDependencies
        {
            Storage = privateStorage.Object,
            Options = Options.Create(new CloudStorageOptions()),
            Jobs = jobs.Object,
            PublicRevocation = harness.Service
        });

        var deleted = await catalog.UnpublishAsync("parcels", CancellationToken.None);

        deleted.Should().BeTrue();
        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" &&
            r.Reason == PublicExportRevocationService.ReasonUnpublished &&
            r.State == PublicExportRevocationState.Completed);
        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        harness.InvalidationRequests.Should().ContainSingle();
    }

    [UnitTest]
    public async Task ExportCatalogUnpublish_WhenRevocationStateStoreFails_PreservesPointerForRetry()
    {
        var failingStateStore = new Mock<IPublicExportStateStore>();
        failingStateStore.Setup(s => s.ListPendingRevocationsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("state store unavailable"));
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            StateStoreOverride = failingStateStore.Object
        });
        var privateStorage = new Mock<ICloudFileStorage>();
        privateStorage.Setup(s => s.ListFilesAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        privateStorage.Setup(s => s.UploadAsync(It.IsAny<FileUploadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UploadResult { Success = true });
        var catalog = new ExportCatalog(new ExportCatalogDependencies
        {
            Storage = privateStorage.Object,
            Options = Options.Create(new CloudStorageOptions()),
            Jobs = new Mock<ITileCacheJobService>().Object,
            PublicRevocation = harness.Service
        });

        var act = () => catalog.UnpublishAsync("parcels", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*state store unavailable*");
        privateStorage.Verify(
            s => s.UploadAsync(
                It.Is<FileUploadRequest>(r => r.ObjectKeyOverride != null && r.ObjectKeyOverride.EndsWith("unpublished.json", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        privateStorage.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenExportHasNoActivePointer_RevokesExportAsUnpublished()
    {
        var now = DateTimeOffset.UtcNow;
        var privateStorage = CreatePrivateExportStorage(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["exports/roads/current.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("roads", "v1", "v1/collection.json", now),
                ExportVersionJsonContext.Default.ExportPointer)
        });
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            PrivateStorage = privateStorage
        });

        await harness.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" &&
            r.Reason == PublicExportRevocationService.ReasonUnpublished &&
            r.State == PublicExportRevocationState.Completed);
        harness.StateStore.Promoted.Keys.Should().Equal("roads");
    }

    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenUnpublishedMarkerIsNewerThanPointer_RevokesExportAsUnpublished()
    {
        var now = DateTimeOffset.UtcNow;
        var privateStorage = CreatePrivateExportStorage(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["exports/parcels/current.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("parcels", "v1", "v1/collection.json", now.AddMinutes(-2)),
                ExportVersionJsonContext.Default.ExportPointer),
            ["exports/parcels/unpublished.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportUnpublishedMarker
                {
                    ExportId = "parcels",
                    ServiceId = "svc-parcels",
                    LayerId = "7",
                    UnpublishedAt = now.AddMinutes(-1)
                },
                ExportVersionJsonContext.Default.ExportUnpublishedMarker),
            ["exports/roads/current.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("roads", "v1", "v1/collection.json", now),
                ExportVersionJsonContext.Default.ExportPointer)
        });
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            PrivateStorage = privateStorage
        });

        await harness.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" &&
            r.Reason == PublicExportRevocationService.ReasonUnpublished &&
            r.State == PublicExportRevocationState.Completed);
        harness.StateStore.Promoted.Keys.Should().Equal("roads");
    }

    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenRepublishedAfterStaleUnpublishedMarker_KeepsPromotedExport()
    {
        var now = DateTimeOffset.UtcNow;
        var privateStorage = CreatePrivateExportStorage(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["exports/parcels/current.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("parcels", "v2", "v2/collection.json", now),
                ExportVersionJsonContext.Default.ExportPointer),
            ["exports/parcels/unpublished.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportUnpublishedMarker
                {
                    ExportId = "parcels",
                    ServiceId = "svc-parcels",
                    LayerId = "7",
                    UnpublishedAt = now.AddMinutes(-5)
                },
                ExportVersionJsonContext.Default.ExportUnpublishedMarker),
            ["exports/roads/current.json"] = JsonSerializer.SerializeToUtf8Bytes(
                new ExportPointer("roads", "v1", "v1/collection.json", now),
                ExportVersionJsonContext.Default.ExportPointer)
        });
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = true,
            PrivateStorage = privateStorage
        });

        await harness.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        harness.StateStore.Revocations.Should().BeEmpty();
        harness.StateStore.Promoted.Keys.Should().BeEquivalentTo(["parcels", "roads"]);
    }

    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenPrivateStorageThrowsForOneExport_StillRevokesIneligibleSiblingAndRethrows()
    {
        var storage = new Mock<ICloudFileStorage>();
        storage.Setup(s => s.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("transient storage timeout"));
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = false,
            PrivateStorage = storage.Object
        });

        var act = () => harness.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("*transient storage timeout*");
        harness.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" &&
            r.Reason == PublicExportRevocationService.ReasonAccessRestricted &&
            r.State == PublicExportRevocationState.Completed);
        harness.StateStore.Promoted.Keys.Should().Equal("roads");
    }

    // Keys are relative to the default publish root, which ExportStore prepends (for example "pmtiles/").
    private static ICloudFileStorage CreatePrivateExportStorage(Dictionary<string, byte[]> objects)
    {
        var root = PMTilesPublishKeyRoot.Resolve(new CloudStorageOptions());
        var rooted = objects.ToDictionary(
            entry => string.IsNullOrEmpty(root) ? entry.Key : $"{root}/{entry.Key}",
            entry => entry.Value,
            StringComparer.Ordinal);
        var storage = new Mock<ICloudFileStorage>();
        storage.Setup(s => s.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) =>
                rooted.TryGetValue(key, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
        return storage.Object;
    }

    [UnitTest]
    public async Task SweepEligibility_WhenPolicyStoreThrows_DoesNotRevokeOrDeletePromotedExport()
    {
        var setup = CreatePolicyFailureSetup(roadsAllowAnonymous: false);

        await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        setup.StateStore.Promoted.Keys.Should().Contain("parcels");
        setup.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/collection.json");
        setup.StateStore.Revocations.Values.Should().NotContain(r => r.PublicationId == "parcels");
        setup.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "roads" && r.State == PublicExportRevocationState.Completed);
        setup.ServiceLogger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("parcels", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task PromoteAsync_WhenPolicyStoreThrows_RefusesPromotion()
    {
        var harness = PromotionHarness.Create();
        var eligibility = CreatePolicyEligibility(new ToggleableThrowingRlsSource(() => true));
        var snapshot = PromotionHarness.CreateSnapshot(harness.Input.Resource, harness.Input.Service);
        var promoter = new PublicExportPromoter(
            new PublicExportPromoterDependencies
            {
                PrivateStorage = harness.PublicStorage.Storage.Object,
                Eligibility = eligibility,
                GraphProvider = new DynamicGraphProvider(() => snapshot),
                Revocation = harness.Revocation,
                StateStore = harness.StateStore,
                Canary = new ReadableCanary(),
                OpsNotifier = new NoOpOpsNotifier()
            },
            harness.Destination);

        var status = await promoter.PromoteAsync(harness.Input, CancellationToken.None);

        status.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        status.Reason.Should().Be(PublicExportEligibility.ReasonPolicyEvaluationFailed);
        harness.PublicStorage.Objects.Should().BeEmpty();
        harness.StateStore.Promoted.Should().BeEmpty();
    }

    [UnitTest]
    public async Task HostedService_WhenPolicyStoreThrows_RetriesOnNextTickAndEscalatesWhenPersistent()
    {
        var shouldThrow = true;
        var parcelsAllowAnonymous = true;
        var setup = CreatePolicyFailureSetup(
            roadsAllowAnonymous: true,
            shouldThrow: () => shouldThrow,
            parcelsAllowAnonymous: () => parcelsAllowAnonymous);
        using var hosted = setup.CreateHostedService();

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.StateStore.Promoted.Keys.Should().Contain("parcels");
        setup.RlsSource.Calls.Should().Be(1);

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.RlsSource.Calls.Should().Be(2);

        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.RlsSource.Calls.Should().Be(3);
        setup.HostedLogger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error);

        shouldThrow = false;
        parcelsAllowAnonymous = false;
        (await hosted.RunCycleAsync(CancellationToken.None)).Should().BeTrue();
        setup.StateStore.Promoted.Keys.Should().NotContain("parcels");
        setup.StateStore.Revocations.Values.Should().ContainSingle(r =>
            r.PublicationId == "parcels" && r.State == PublicExportRevocationState.Completed);
    }

    private static PolicyFailureSetup CreatePolicyFailureSetup(
        bool roadsAllowAnonymous,
        Func<bool>? shouldThrow = null,
        Func<bool>? parcelsAllowAnonymous = null)
    {
        var rlsSource = new ToggleableThrowingRlsSource(shouldThrow ?? (() => true));
        var publicStorage = new FakePublicStorage();
        publicStorage.Objects["data/publications/parcels/v1/collection.json"] = [1];
        publicStorage.Objects["data/publications/roads/v1/collection.json"] = [2];
        publicStorage.Objects["data/catalog.json"] = "{}"u8.ToArray();
        var stateStore = CreatePromotedParcelsAndRoadsStore();
        var destination = new PublicPublicationDestination(publicStorage.Storage.Object, new Uri("https://cdn.example.test/"));
        var graphProvider = new DynamicGraphProvider(() => BuildPolicyGraph(
            parcelsAllowAnonymous?.Invoke() ?? true, roadsAllowAnonymous));
        var serviceLogger = new CapturingLogger<PublicExportRevocationService>();
        var hostedLogger = new CapturingLogger<PublicExportRevocationHostedService>();
        var service = new PublicExportRevocationService(
            new PublicExportRevocationDependencies
            {
                StateStore = stateStore,
                Eligibility = CreatePolicyEligibility(rlsSource),
                GraphProvider = graphProvider,
                CdnInvalidation = new CdnInvalidationService(new CompletedCdnInvalidator(), NullLogger<CdnInvalidationService>.Instance),
                OpsNotifier = new NoOpOpsNotifier(),
                Configuration = CreateDistributionConfig(),
                Destination = destination,
                StatusReader = new CompletedInvalidationStatusReader()
            },
            serviceLogger);
        return new PolicyFailureSetup
        {
            Service = service,
            Destination = destination,
            StateStore = stateStore,
            PublicStorage = publicStorage,
            RlsSource = rlsSource,
            ServiceLogger = serviceLogger,
            HostedLogger = hostedLogger
        };
    }

    private static InMemoryPublicExportStateStore CreatePromotedParcelsAndRoadsStore()
    {
        var store = new InMemoryPublicExportStateStore();
        store.Promoted["parcels"] = PromotedParcels();
        store.Promoted["roads"] = new PromotedExportRecord
        {
            PublicationId = "roads",
            Version = "v1",
            ServiceId = "svc-roads",
            ResourceId = "res-roads",
            Title = "Roads",
            CollectionUrl = "https://cdn.example.test/data/publications/roads/v1/collection.json",
            CatalogUrl = "https://cdn.example.test/data/catalog.json"
        };
        return store;
    }

    private static PublicExportEligibility CreatePolicyEligibility(IRowLevelSecurityFilterSource rlsSource)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator>(new PolicyAllowAnonymousEvaluator());
        services.AddSingleton(rlsSource);
        return new PublicExportEligibility(services.BuildServiceProvider());
    }

    private static IConfiguration CreateDistributionConfig()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PublicExportRevocationService.DistributionIdSetting] = "E123DIST" })
            .Build();

    private static MetadataV2GraphSnapshot BuildPolicyGraph(bool parcelsAllowAnonymous, bool roadsAllowAnonymous)
        => new(
            new MetadataV2Graph
            {
                Revision = 2,
                Services =
                [
                    new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels-svc" } },
                    new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-roads", Name = "roads-svc" } }
                ],
                Resources =
                [
                    new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" }, AccessPolicy = new AccessPolicy { AllowAnonymous = parcelsAllowAnonymous } },
                    new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res-roads", Name = "roads" }, AccessPolicy = new AccessPolicy { AllowAnonymous = roadsAllowAnonymous } }
                ],
                Publications =
                [
                    new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "parcels" }, ServiceId = "svc-parcels", ResourceId = "res-parcels", LayerIndex = 0 },
                    new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-roads", Name = "roads" }, ServiceId = "svc-roads", ResourceId = "res-roads", LayerIndex = 1 }
                ]
            },
            "etag-2",
            DateTimeOffset.UtcNow);

    private sealed class PolicyFailureSetup
    {
        public required PublicExportRevocationService Service { get; init; }
        public required IPublicPublicationDestination Destination { get; init; }
        public required InMemoryPublicExportStateStore StateStore { get; init; }
        public required FakePublicStorage PublicStorage { get; init; }
        public required ToggleableThrowingRlsSource RlsSource { get; init; }
        public required CapturingLogger<PublicExportRevocationService> ServiceLogger { get; init; }
        public required CapturingLogger<PublicExportRevocationHostedService> HostedLogger { get; init; }

        public PublicExportRevocationHostedService CreateHostedService()
        {
            var services = new ServiceCollection();
            services.AddSingleton(Destination);
            services.AddSingleton(Service);
            return new PublicExportRevocationHostedService(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                HostedLogger);
        }
    }

    private sealed class ToggleableThrowingRlsSource(Func<bool> shouldThrow) : IRowLevelSecurityFilterSource
    {
        public int Calls { get; private set; }

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
        {
            if (string.Equals(resource.Metadata.Id, "res-parcels", StringComparison.Ordinal))
            {
                Calls++;
                if (shouldThrow())
                {
                    throw new InvalidOperationException("Transient policy database outage");
                }
            }

            return Task.FromResult<SqlFragment?>(null);
        }
    }

    private sealed class PolicyAllowAnonymousEvaluator : IAccessPolicyEvaluator
    {
        public Task<DomainAccessDecision> EvaluateAsync(ClaimsPrincipal principal, string resource, string action)
            => Task.FromResult(DomainAccessDecision.Allowed());

        public DomainAccessDecision Evaluate(ClaimsPrincipal principal, string resource, string action)
            => DomainAccessDecision.Allowed();

        public Task<DomainAccessDecision> EvaluateAsync(ClaimsPrincipal principal, AccessPolicy? layerPolicy, AccessPolicy? servicePolicy, object? scope = null)
            => Task.FromResult(Evaluate(principal, layerPolicy, servicePolicy, scope));

        public DomainAccessDecision Evaluate(ClaimsPrincipal principal, AccessPolicy? layerPolicy, AccessPolicy? servicePolicy, object? scope = null)
            => layerPolicy?.AllowAnonymous == false ? DomainAccessDecision.RequiresAuth("Restricted") : DomainAccessDecision.Allowed();
    }

    private sealed class DynamicGraphProvider(Func<MetadataV2GraphSnapshot> snapshotFactory) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshotFactory());

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }

    private sealed class CompletedCdnInvalidator : ICdnInvalidator
    {
        public Task<CdnInvalidationResult> InvalidateAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
            => Task.FromResult(new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, "INV-1"));
    }

    private sealed class CompletedInvalidationStatusReader : ICdnInvalidationStatusReader
    {
        public Task<CdnInvalidationStatusResult> ReadAsync(CdnInvalidationReceipt receipt, CancellationToken cancellationToken = default)
            => Task.FromResult(new CdnInvalidationStatusResult(CdnInvalidationStatus.Completed));
    }

    private sealed class ReadableCanary : IPublicExportCanary
    {
        public Task<PublicExportCanaryResult> CheckAsync(Uri publicUrl, CancellationToken cancellationToken)
            => Task.FromResult(PublicExportCanaryResult.Readable);
    }

    private sealed class NoOpOpsNotifier : IPublicExportOpsNotifier
    {
        public Task NotifyCanaryFailedAsync(PublicExportCanaryFailure failure, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task NotifyRevocationFailedAsync(PublicExportRevocationRecord record, string detail, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
