// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Exports;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Honua.Server.Tests.Features.Admin.Exports;

[Collection("Unit")]
public sealed partial class PublicExportPromotionTests
{
    [UnitTest]
    public void CacheControl_PublicImmutable_UsesOneYearImmutableHeader()
    {
        StoredObjectCacheControl.For(StoredObjectCachePolicy.PublicImmutable)
            .Should().Be("public, max-age=31536000, immutable");
    }

    [UnitTest]
    public async Task PromoteAsync_WhenPublicDataDisabled_ReportsNotConfiguredWithoutError()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { DestinationConfigured = false });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.NotConfigured);
        result.Reason.Should().Be(PublicExportPromoter.NotConfiguredMessage);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithTenancyEnabled_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { MultiTenancyEnabled = true });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonMultiTenancyEnabled);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithAnonymousAccessDenied_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { AnonymousAllowed = false });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonAnonymousDenied);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithPermanentRowFilter_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { PermanentFilter = "status = 'public'" });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithAnonymousRlsFilter_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { RlsFilter = new SqlFragment("region = @p0", ["west"]) });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithHiddenSchemaField_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { HasHiddenField = true });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonHiddenField);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WithAnonymousFieldMask_RefusesAndStaysSignedIn()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { MaskedFields = ["owner_ssn"] });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonHiddenField);
        harness.PublicStorage.Writes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task PromoteAsync_WritesArtifactsThenCollectionThenRootCatalogLast_WithCorrectCachePolicies()
    {
        var harness = PromotionHarness.Create();

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        result.CollectionUrl.Should().Be("https://cdn.example.test/data/publications/parcels/v1/collection.json");
        result.CatalogUrl.Should().Be("https://cdn.example.test/data/catalog.json");

        harness.PublicStorage.Writes.Select(w => w.Key).Should().Equal(
            "data/publications/parcels/v1/parcels.pmtiles",
            "data/publications/parcels/v1/parcels.parquet",
            "data/publications/parcels/v1/README.md",
            "data/publications/parcels/v1/collection.json",
            "data/catalog.json");

        harness.PublicStorage.Writes.Take(4).Should().OnlyContain(w => w.CachePolicy == StoredObjectCachePolicy.PublicImmutable);
        harness.PublicStorage.Writes.Last().CachePolicy.Should().Be(StoredObjectCachePolicy.PublicReplacedInPlace);

        var catalog = JsonNode.Parse(harness.PublicStorage.Objects["data/catalog.json"])!.AsObject();
        catalog["type"]!.GetValue<string>().Should().Be("Catalog");
        catalog["stac_version"]!.GetValue<string>().Should().Be("1.1.0");
        catalog["links"]!.AsArray().Select(n => n!["href"]!.GetValue<string>())
            .Should().Contain("./publications/parcels/v1/collection.json");
    }

    [UnitTest]
    public async Task PromoteAsync_WithEarlierRevocationStillRequested_FinishesItBeforeCopying()
    {
        var harness = PromotionHarness.Create();
        await harness.StateStore.SaveRevocationAsync(new PublicExportRevocationRecord
        {
            RevocationId = "rev-stalled",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-earlier",
            State = PublicExportRevocationState.Requested,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        (await harness.StateStore.ListPendingRevocationsAsync(CancellationToken.None)).Should().BeEmpty();
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/collection.json");
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().NotBeNull();
    }

    [UnitTest]
    public async Task PromoteAsync_WhenEarlierRevocationCannotFinish_StaysSignedInWithoutCopying()
    {
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            InvalidationResult = new CdnInvalidationResult(CdnInvalidationOutcome.Failed, "Throttled")
        });
        await harness.StateStore.SaveRevocationAsync(new PublicExportRevocationRecord
        {
            RevocationId = "rev-stalled",
            PublicationId = "parcels",
            Reason = PublicExportRevocationService.ReasonAccessRestricted,
            ChangeId = "chg-earlier",
            State = PublicExportRevocationState.CatalogRewritten,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportPromoter.RevocationPendingReason);
        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task PromoteAsync_RetryAfterCrashBetweenArtifactsAndPointer_IsIdempotentAndSkipsUploadedObjects()
    {
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            FailOnPublicKeyOnce = "data/publications/parcels/v1/collection.json"
        });

        var firstAttempt = () => harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);
        await firstAttempt.Should().ThrowAsync<InvalidOperationException>();

        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/parcels.pmtiles");
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v1/parcels.parquet");
        harness.PublicStorage.Objects.Keys.Should().NotContain("data/catalog.json");
        var uploadsBeforeRetry = harness.PublicStorage.Writes.Count;

        var secondResult = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        secondResult.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        var retryWrites = harness.PublicStorage.Writes.Skip(uploadsBeforeRetry).Select(w => w.Key).ToArray();
        retryWrites.Should().Equal(
            "data/publications/parcels/v1/collection.json",
            "data/catalog.json");
    }

    [UnitTest]
    public async Task PromoteAsync_CanaryFailure_RecordsUnreadableAndPostsOpsFinding()
    {
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            CanaryResult = PublicExportCanaryResult.Unreadable("Public URL returned HTTP 403.")
        });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.PromotedUnreadable);
        result.Reason.Should().Contain(OpsNotificationPublicExportNotifier.CanaryFindingTitle);
        result.Reason.Should().Contain("403");

        var saved = await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None);
        saved.Should().NotBeNull();
        saved!.CanaryState.Should().Be(PublicExportCanaryState.Unreadable);
        harness.CanaryNotices.Should().ContainSingle(n => n.PublicationId == "parcels" && n.Detail.Contains("403"));
    }

    [UnitTest]
    public async Task PromoteAsync_WhenLayerRestrictedBeforePromotion_RefusesWithoutWritingObjectsOrCatalog()
    {
        var restrictedResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels", Title = "Parcels" },
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'public'" }
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels-svc" }
        };
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            CurrentSnapshots = [PromotionHarness.CreateSnapshot(restrictedResource, service)]
        });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        harness.PublicStorage.Objects.Keys.Should().NotContain("data/catalog.json");
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task PromoteAsync_WhenLayerRestrictedDuringPromotion_RevokesObjectsRewritesCatalogAndReturnsStaysSignedIn()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels-svc" }
        };
        var eligibleResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels", Title = "Parcels" }
        };
        var restrictedResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels", Title = "Parcels" },
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'public'" }
        };
        var harness = PromotionHarness.Create(new PromotionScenario
        {
            CurrentSnapshots =
            [
                PromotionHarness.CreateSnapshot(eligibleResource, service),
                PromotionHarness.CreateSnapshot(restrictedResource, service)
            ]
        });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
        harness.PublicStorage.Objects.Keys.Should().NotContain(k => k.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        var catalog = JsonNode.Parse(harness.PublicStorage.Objects["data/catalog.json"])!.AsObject();
        catalog["links"]!.AsArray().Select(n => n!["href"]!.GetValue<string>())
            .Should().NotContain(href => href.Contains("parcels", StringComparison.Ordinal));
        harness.InvalidationRequests.Should().ContainSingle();
        (await harness.StateStore.GetPromotedAsync("parcels", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public void PairedPublishJobRoute_AgentIdentifiedAdminKey_IsRefusedByAgentRouteAdmission()
    {
        const string route = "/api/v{version:apiVersion}/admin/tile-operations/jobs";
        var agent = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AdminApiKeyPermission.PermissionClaimType, AgentPrincipal.AgentGrant)], "test"));
        var context = new DefaultHttpContext { User = agent };
        context.Request.Method = HttpMethods.Post;
        context.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse(route),
            order: 0,
            EndpointMetadataCollection.Empty,
            displayName: route));

        AgentRouteAdmissionMiddleware.IsRefused(context).Should().BeTrue();
    }
}
