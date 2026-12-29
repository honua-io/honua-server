// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed class PublicExportPromoterRaceTests
{
    [UnitTest]
    public async Task PromoteAsync_ExportDeletedDuringCanary_DoesNotResurrectPromotedRecord()
    {
        var exportId = string.Empty;
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            CanaryResult = PublicExportCanaryResult.Unreadable("404 Not Found"),
            OnCanaryCheck = store => store.DeletePromotedAsync(exportId, CancellationToken.None)
        });
        exportId = harness.Input.Descriptor.ExportId;

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        (await harness.StateStore.GetPromotedAsync(exportId, CancellationToken.None)).Should().BeNull();
        harness.CanaryNotices.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_ExportSupersededDuringCanary_DoesNotOverwriteNewerVersion()
    {
        var exportId = string.Empty;
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            CanaryResult = PublicExportCanaryResult.Unreadable("timeout"),
            OnCanaryCheck = async store =>
            {
                var current = await store.GetPromotedAsync(exportId, CancellationToken.None);
                await store.SavePromotedAsync(current! with { Version = "v-newer", CanaryState = PublicExportCanaryState.Readable }, CancellationToken.None);
            }
        });
        exportId = harness.Input.Descriptor.ExportId;

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        var stored = await harness.StateStore.GetPromotedAsync(exportId, CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.Version.Should().Be("v-newer");
        stored.CanaryState.Should().Be(PublicExportCanaryState.Readable);
        harness.CanaryNotices.Should().BeEmpty();
    }
}
