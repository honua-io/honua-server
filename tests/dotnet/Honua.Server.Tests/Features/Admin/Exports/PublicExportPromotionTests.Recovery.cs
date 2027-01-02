// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Tests.Features.Alerts;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed partial class PublicExportPromotionTests
{
    [UnitTest]
    public async Task PromoteAsync_WhenFirstCopyFailsAndLayerBecomesIneligible_SweepRemovesCopiedFiles()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels-svc" }
        };
        var eligibleResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels", Title = "Parcels" }
        };
        var restrictedResource = eligibleResource with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'public'" }
        };
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            FailOnPublicKeyOnce = "data/publications/parcels/v1/parcels.parquet",
            CurrentSnapshots =
            [
                PromotionHarness.CreateSnapshot(eligibleResource, service),
                PromotionHarness.CreateSnapshot(restrictedResource, service)
            ]
        });

        await ((Func<Task>)(() => harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None)))
            .Should().ThrowAsync<InvalidOperationException>();
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/parcels.pmtiles");
        harness.PublicStorage.Objects.Keys.Should().NotContain("data/catalog.json");

        await harness.Revocation.SweepEligibilityAsync(CancellationToken.None);

        harness.PublicStorage.Objects.Keys
            .Where(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal))
            .Should().BeEmpty();
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task PromoteAsync_WhenRootCatalogChangesConcurrently_RetriesConditionallyAndKeepsBothExports()
    {
        var harness = PromotionHarness.Create();
        await harness.StateStore.SavePromotedAsync(RoadsRecord(), CancellationToken.None);
        var conditionalCatalogWrites = SimulateSingleCatalogConflict(harness.PublicStorage);

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        conditionalCatalogWrites().Should().Be(2);
        var catalog = JsonNode.Parse(harness.PublicStorage.Objects[PublicPublicationDestination.RootCatalogKey])!.AsObject();
        var hrefs = catalog["links"]!.AsArray().Select(n => n!["href"]!.GetValue<string>()).ToArray();
        hrefs.Should().Contain("./publications/parcels/v1/collection.json");
        hrefs.Should().Contain("./publications/roads/v1/collection.json");
    }

    [UnitTest]
    public async Task HostedService_WhenUnreadablePublicUrlStartsToAnswer_RecordsItAsReadable()
    {
        var answer = PublicExportCanaryResult.Unreadable("Public URL returned HTTP 503.");
        var harness = PromotionHarness.Create(new PromotionScenario { CurrentCanaryResult = () => answer });
        var clock = new AdjustableAlertClock();
        using var hosted = harness.CreateHostedService(clock);
        (await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None))
            .Status.Should().Be(PublicExportDeliveryStatus.PromotedUnreadable);

        await hosted.RunCycleAsync(CancellationToken.None);
        harness.StateStore.Promoted["parcels"].CanaryState.Should().Be(PublicExportCanaryState.Unreadable);
        harness.CanaryNotices.Should().ContainSingle("a recheck with the same outcome must not repeat the notice");

        answer = PublicExportCanaryResult.Readable;
        clock.Advance(PublicExportRevocationHostedService.EligibilitySweepInterval);
        await hosted.RunCycleAsync(CancellationToken.None);

        var record = harness.StateStore.Promoted["parcels"];
        record.CanaryState.Should().Be(PublicExportCanaryState.Readable);
        var delivery = PublicExportPromoter.DeliveryOf(record);
        delivery.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        delivery.CollectionUrl.Should().Be("https://cdn.example.test/data/publications/parcels/v1/collection.json");
    }

    private static PromotedExportRecord RoadsRecord() => new()
    {
        PublicationId = "roads",
        Version = "v1",
        ServiceId = "svc-roads",
        ResourceId = "res-roads",
        StorageLayerId = 8,
        Title = "Roads",
        CollectionUrl = "https://cdn.example.test/data/publications/roads/v1/collection.json",
        CatalogUrl = "https://cdn.example.test/data/catalog.json",
        PromotedAt = DateTimeOffset.UtcNow,
        CanaryState = PublicExportCanaryState.Readable
    };

    private static Func<int> SimulateSingleCatalogConflict(FakePublicStorage storage)
    {
        var conflictedOnce = false;
        var writes = 0;
        storage.OnUploadIfMatch = (request, _) =>
        {
            if (request.ObjectKeyOverride != PublicPublicationDestination.RootCatalogKey)
            {
                return null;
            }

            writes++;
            if (conflictedOnce)
            {
                return null;
            }

            conflictedOnce = true;
            storage.Objects[PublicPublicationDestination.RootCatalogKey] = "{}"u8.ToArray();
            storage.ETags[PublicPublicationDestination.RootCatalogKey] = "etag-concurrent";
            return UploadResult.CreateFailure("Precondition failed");
        };
        return () => writes;
    }
}
