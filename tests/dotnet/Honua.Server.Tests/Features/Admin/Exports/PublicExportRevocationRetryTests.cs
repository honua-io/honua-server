// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed class PublicExportRevocationRetryTests
{
    [UnitTest]
    public async Task RequestRevocation_WhenReopeningLongStalledRecord_StartsAFreshPollWindowWithoutFailureNotice()
    {
        var harness = RevocationHarness.Create(new RevocationScenario
        {
            AnonymousAllowed = false,
            PollStatus = CdnInvalidationStatus.Pending
        });
        var longAgo = DateTimeOffset.UtcNow.AddHours(-2);
        await harness.StateStore.SaveRevocationAsync(
            StalledRecord(PublicExportRevocationState.CatalogRewritten) with
            {
                AttemptCount = 4,
                CreatedAt = longAgo,
                UpdatedAt = longAgo
            },
            CancellationToken.None);

        var before = DateTimeOffset.UtcNow;
        var reopened = await harness.Service.RequestRevocationAsync(
            new PublicExportRevocationRequest("parcels", PublicExportRevocationService.ReasonAccessRestricted, "chg-second"),
            CancellationToken.None);

        reopened.State.Should().Be(PublicExportRevocationState.InvalidationCreated);
        reopened.AttemptCount.Should().Be(1);
        reopened.NextAttemptAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow + PublicExportRevocationService.RetryBackoffs[0]);
        reopened.CreatedAt.Should().BeOnOrAfter(before);
        harness.FailureNotices.Should().BeEmpty();
    }

    [UnitTest]
    public async Task TryCompletePending_WhileRevocationIsBackingOff_RefusesWithoutRetryingTheStep()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });
        await harness.StateStore.SaveRevocationAsync(
            StalledRecord(PublicExportRevocationState.CatalogRewritten) with
            {
                NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(5)
            },
            CancellationToken.None);

        var completed = await harness.Service.TryCompletePendingAsync("parcels", CancellationToken.None);

        completed.Should().BeFalse();
        harness.InvalidationRequests.Should().BeEmpty();
        harness.FailureNotices.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Advance_WithStaleCopyOfRevocationCompletedSince_LeavesTheNewPromotionInPlace()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });
        var stale = StalledRecord(PublicExportRevocationState.Requested);
        await harness.StateStore.SaveRevocationAsync(stale, CancellationToken.None);
        (await harness.Service.TryCompletePendingAsync("parcels", CancellationToken.None)).Should().BeTrue();
        var promotedAgain = harness.StateStore.Promoted["roads"] with { PublicationId = "parcels", Version = "v2" };
        await harness.StateStore.SavePromotedAsync(promotedAgain, CancellationToken.None);
        harness.PublicStorage.Objects["data/publications/parcels/v2/collection.json"] = [5];

        var result = await harness.Service.AdvanceAsync(stale, CancellationToken.None);

        result.State.Should().Be(PublicExportRevocationState.Completed);
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v2/collection.json");
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None))!.Version.Should().Be("v2");
    }

    [UnitTest]
    public async Task Advance_WhileAPromotionHoldsThePublication_WaitsAndThenLeavesTheNewPromotionInPlace()
    {
        var harness = RevocationHarness.Create(new RevocationScenario { AnonymousAllowed = false });
        var stale = StalledRecord(PublicExportRevocationState.Requested);
        await harness.StateStore.SaveRevocationAsync(stale, CancellationToken.None);

        Task<PublicExportRevocationRecord> sweep;
        using (await PublicExportPublicationTurn.EnterAsync("parcels", CancellationToken.None))
        {
            sweep = harness.Service.AdvanceAsync(stale, CancellationToken.None);
            sweep.IsCompleted.Should().BeFalse();
            (await harness.Service.TryCompletePendingAsync("parcels", CancellationToken.None)).Should().BeTrue();
            var promotedAgain = harness.StateStore.Promoted["roads"] with { PublicationId = "parcels", Version = "v2" };
            await harness.StateStore.SavePromotedAsync(promotedAgain, CancellationToken.None);
            harness.PublicStorage.Objects["data/publications/parcels/v2/collection.json"] = [5];
        }

        (await sweep).State.Should().Be(PublicExportRevocationState.Completed);
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v2/collection.json");
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None))!.Version.Should().Be("v2");
    }

    private static PublicExportRevocationRecord StalledRecord(PublicExportRevocationState state) => new()
    {
        RevocationId = "rev-stalled",
        PublicationId = "parcels",
        Reason = PublicExportRevocationService.ReasonAccessRestricted,
        ChangeId = "chg-first",
        State = state,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };
}
