// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Publishing.Content;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ContentPublicationServiceTests
{
    private const string Actor = "tester";

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_CreatesImmutableRevisionOneAndActiveRoute()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "quarterly-map",
            Title = "Quarterly Map",
            ContentPayload = "payload",
        };

        var detail = await service.PublishAsync(request, Actor, "corr-1");

        detail.Route.RouteSlug.Should().Be("quarterly-map");
        detail.Route.RoutePath.Should().Be("/api/v1/published/quarterly-map");
        detail.Route.ActiveRevision.Should().Be(1);
        detail.Route.Lifecycle.Should().Be(ContentPublicationLifecycle.Active);
        detail.Versions.Should().ContainSingle();
        var version = detail.Versions[0];
        version.Revision.Should().Be(1);
        version.ContentHash.Should().Be(ContentPublicationCrypto.Sha256Hex("payload"));
        version.PublicationId.Should().Be(detail.Route.PublicationId);
        detail.Route.ActiveVersionId.Should().Be(version.VersionId);
    }

    [UnitTest]
    public async Task GetLatestRouteStatesBySourceContentIds_ReturnsNewestVersionsRouteAndOmitsUnmatchedIds()
    {
        // Studio's content-item list endpoint batch-resolves publication
        // badges by the convention sourceContentId == Studio itemId. This exercises the store
        // method directly: the newest version's route wins per source content id, ids with no
        // matching version are omitted, and an unrelated publication for a different source
        // content id does not leak into the result.
        var (service, store) = CreateService();
        var studioItemA = Guid.NewGuid().ToString("D");
        var studioItemB = Guid.NewGuid().ToString("D");
        var unrelated = Guid.NewGuid().ToString("D");

        var detailA = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map-a", SourceContentId = studioItemA },
            Actor,
            null);
        await service.RepublishAsync(
            detailA.Route.PublicationId,
            new RepublishContentRequest { SourceContentId = studioItemA, ExpectedEtag = detailA.Route.Etag },
            Actor,
            null);
        await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Dashboard, RouteSlug = "dash-b", SourceContentId = studioItemB },
            Actor,
            null);
        await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Report, RouteSlug = "report-unrelated", SourceContentId = unrelated },
            Actor,
            null);

        var badges = await store.GetLatestRouteStatesBySourceContentIdsAsync([studioItemA, studioItemB, "no-such-item"]);

        badges.Should().HaveCount(2);
        badges[studioItemA].RouteSlug.Should().Be("map-a");
        badges[studioItemA].ActiveRevision.Should().Be(2, "the newest (republished) version's route must win");
        badges[studioItemB].RouteSlug.Should().Be("dash-b");
        badges.Should().NotContainKey("no-such-item");
        badges.Should().NotContainKey(unrelated);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task List_LoadsPageVersionsInOneBatch_NewestFirstAndOmitsUnknownIds()
    {
        var store = new CountingPublicationStore(new InMemoryContentPublicationStore());
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);

        var first = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "page-a", Title = "first" },
            Actor,
            null);
        await service.RepublishAsync(
            first.Route.PublicationId,
            new RepublishContentRequest { ExpectedEtag = first.Route.Etag, Title = "second" },
            Actor,
            null);
        var second = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Dashboard, RouteSlug = "page-b" },
            Actor,
            null);

        store.ResetCounts();
        var archived = await service.ListAsync(new ContentPublicationListQuery
        {
            Lifecycle = ContentPublicationLifecycle.Archived,
        });
        archived.Items.Should().BeEmpty();
        store.BatchVersionListCalls.Should().Be(0);
        store.SingleVersionListCalls.Should().Be(0);

        var page = await service.ListAsync(new ContentPublicationListQuery { Limit = 25 });

        store.SingleVersionListCalls.Should().Be(0);
        store.BatchVersionListCalls.Should().Be(1);
        store.LastBatchIds.Should().BeEquivalentTo([first.Route.PublicationId, second.Route.PublicationId]);
        page.Total.Should().Be(2);
        page.Items.Select(item => item.Route.PublicationId).Should().Equal(
            first.Route.PublicationId,
            second.Route.PublicationId);
        page.Items[0].Versions.Select(version => version.Revision).Should().Equal(2, 1);
        page.Items[0].Versions[0].Title.Should().Be("second");
        page.Items[1].Versions.Should().ContainSingle().Which.Revision.Should().Be(1);

        var bounded = await store.ListVersionsByPublicationIdsAsync(
            [first.Route.PublicationId, first.Route.PublicationId, "not-a-guid"],
            limit: 1);
        bounded.Should().ContainSingle().Which.Key.Should().Be(first.Route.PublicationId);
        bounded[first.Route.PublicationId].Should().ContainSingle().Which.Revision.Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_DuplicateSlug_ThrowsConflict()
    {
        var (service, _) = CreateService();
        await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "dash" }, Actor, null);

        var act = () => service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Dashboard, RouteSlug = "dash" }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationConflictException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithUndefinedPolicyVisibility_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Policy = new ContentPublicationPolicy { Visibility = (ContentPublicationVisibility)999 },
        };

        var act = () => service.PublishAsync(request, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*visibility*");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_AllocatesNextRevision_MovesPointer_AndKeepsOldVersionImmutable()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map", ContentPayload = "v1" }, Actor, null);
        var v1Id = published.Route.ActiveVersionId;
        var originalEtag = published.Route.Etag;

        var republished = await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { ContentPayload = "v2" }, Actor, null);

        republished.Route.ActiveRevision.Should().Be(2);
        republished.Route.PreviousVersionId.Should().Be(v1Id);
        republished.Route.Etag.Should().NotBe(originalEtag);

        // The original version is still retrievable and unchanged.
        var v1 = await service.GetVersionAsync(published.Route.PublicationId, "1");
        v1.Should().NotBeNull();
        v1!.VersionId.Should().Be(v1Id);
        v1.ContentHash.Should().Be(ContentPublicationCrypto.Sha256Hex("v1"));
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_WithoutTitle_KeepsTheActiveTitle()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "titled-map", Title = "Parcel map", ContentPayload = "v1" }, Actor, null);

        var republished = await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { ContentPayload = "v2" }, Actor, null);
        var renamed = await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { Title = "Parcels 2027" }, Actor, null);

        republished.Versions.Single(version => version.Revision == 2).Title.Should().Be("Parcel map");
        renamed.Versions.Single(version => version.Revision == 3).Title.Should().Be("Parcels 2027");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_WithoutContent_KeepsTheActiveDocumentAndItsHash()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "kept-map", ContentPayload = "v1" }, Actor, null);

        await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { Title = "Renamed" }, Actor, null);

        var renamed = await service.GetVersionAsync(published.Route.PublicationId, "2");
        renamed!.ContentPayload.Should().Be("v1");
        renamed.ContentHash.Should().Be(ContentPublicationCrypto.Sha256Hex("v1"));
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_ReferringToOtherContent_DoesNotServeTheEarlierDocument()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "moved-map", SourceContentId = "source-a", ContentPayload = "v1" }, Actor, null);

        await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { SourceContentId = "source-b", ContentHash = "hash-b" }, Actor, null);

        var moved = await service.GetVersionAsync(published.Route.PublicationId, "2");
        moved!.ContentPayload.Should().BeNull();
        moved.ContentHash.Should().Be("hash-b");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_NamingTheSameReferencesAfterARename_StillKeepsTheDocument()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest
            {
                Kind = ContentPublicationKind.App,
                RouteSlug = "renamed-app",
                SourceContentId = "source-a",
                SourcePackageId = "package-a",
                ContentVersionId = "version-a",
                AppManifestId = "manifest-v1",
                AppBundleArtifactId = "bundle-v1",
                ContentPayload = "v1",
            },
            Actor,
            null);
        var publicationId = published.Route.PublicationId;

        await service.RepublishAsync(publicationId, new RepublishContentRequest { Title = "Renamed" }, Actor, null);
        await service.RepublishAsync(publicationId, new RepublishContentRequest { SourceContentId = "source-a" }, Actor, null);

        var latest = await service.GetVersionAsync(publicationId, "3");
        latest!.ContentPayload.Should().Be("v1");
        latest.ContentHash.Should().Be(ContentPublicationCrypto.Sha256Hex("v1"));
        latest.SourceContentId.Should().Be("source-a");
        latest.SourcePackageId.Should().Be("package-a");
        latest.ContentVersionId.Should().Be("version-a");
        latest.AppManifestId.Should().Be("manifest-v1");
        latest.AppBundleArtifactId.Should().Be("bundle-v1");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_AddingAReferenceTheDocumentLacked_KeepsTheDocument()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "annotated-map", ContentPayload = "v1" }, Actor, null);

        await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { SourceContentId = "source-a" }, Actor, null);

        var annotated = await service.GetVersionAsync(published.Route.PublicationId, "2");
        annotated!.ContentPayload.Should().Be("v1");
        annotated.SourceContentId.Should().Be("source-a");
    }

    [UnitTheory]
    [Operation(Operations.Update)]
    [InlineData("manifest-v2", null)]
    [InlineData(null, "bundle-v2")]
    public async Task Republish_WithANewAppManifestOrBundle_DoesNotServeTheEarlierDocument(string? manifestId, string? bundleId)
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest
            {
                Kind = ContentPublicationKind.App,
                RouteSlug = "upgraded-app",
                AppManifestId = "manifest-v1",
                AppBundleArtifactId = "bundle-v1",
                ContentPayload = "v1",
            },
            Actor,
            null);

        await service.RepublishAsync(
            published.Route.PublicationId,
            new RepublishContentRequest { AppManifestId = manifestId, AppBundleArtifactId = bundleId },
            Actor,
            null);

        var upgraded = await service.GetVersionAsync(published.Route.PublicationId, "2");
        upgraded!.ContentPayload.Should().BeNull();
        upgraded.ContentHash.Should().BeNull();
    }

    [UnitTheory]
    [Operation(Operations.Create)]
    [InlineData("../admin", "routeSlug cannot be used. A route slug is 1 to 200 characters")]
    [InlineData(" ", "routeSlug cannot be used. A route slug is 1 to 200 characters")]
    [InlineData("R11R6-Upper", "routeSlug 'R11R6-Upper' cannot be used as given. A route slug is 1 to 200 characters of lowercase a-z, 0-9 and '-', in segments separated by '/', with no '..'. Use 'r11r6-upper' instead.")]
    [InlineData("r11r6-東京", "Use 'r11r6' instead.")]
    [InlineData("maps/Quarterly Report", "Use 'maps/quarterly-report' instead.")]
    public async Task Publish_WithUnusableRouteSlug_IsRefusedNamingTheRule(string routeSlug, string expectedMessage)
    {
        var (service, _) = CreateService();

        var act = () => service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = routeSlug, ContentPayload = "v1" }, Actor, null);

        var refusal = await act.Should().ThrowAsync<ContentPublicationValidationException>();
        refusal.Which.Message.Should().Contain(expectedMessage);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithOverlongRouteSlug_IsRefused()
    {
        var (service, _) = CreateService();

        var act = () => service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = new string('a', ContentPublicationSlug.MaxLength + 1) }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("routeSlug cannot be used.*");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Rollback_MovesPointerToEarlierVersion_WithoutNewVersion()
    {
        var (service, store) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map", ContentPayload = "v1" }, Actor, null);
        var v1Id = published.Route.ActiveVersionId;
        await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest { ContentPayload = "v2" }, Actor, null);

        var rolledBack = await service.RollbackAsync(published.Route.PublicationId, new RollbackContentRequest { TargetRevision = 1 }, Actor, null);

        rolledBack.Route.ActiveRevision.Should().Be(1);
        rolledBack.Route.ActiveVersionId.Should().Be(v1Id);
        rolledBack.Route.RollbackTargetVersionId.Should().Be(v1Id);
        // No new version row was created — only v1 and v2 exist.
        (await store.ListVersionsAsync(published.Route.PublicationId, 100)).Should().HaveCount(2);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Rollback_ToActiveVersion_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var act = () => service.RollbackAsync(published.Route.PublicationId, new RollbackContentRequest { TargetRevision = 1 }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_MissingPublication_ThrowsNotFound()
    {
        var (service, _) = CreateService();
        var act = () => service.RepublishAsync(Guid.NewGuid().ToString("D"), new RepublishContentRequest(), Actor, null);
        await act.Should().ThrowAsync<ContentPublicationNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.GetById)]
    public async Task GeneratedApp_RevisionPreview_ResolvesExactVersionAfterRouteMoved()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest
        {
            Kind = ContentPublicationKind.App,
            RouteSlug = "app",
            AppManifestId = "manifest-v1",
            AppBundleArtifactId = "bundle-v1",
        }, Actor, null);

        await service.RepublishAsync(published.Route.PublicationId, new RepublishContentRequest
        {
            AppManifestId = "manifest-v2",
            AppBundleArtifactId = "bundle-v2",
        }, Actor, null);

        // Active route is v2, but a preview/reopen of v1 must return v1's manifest.
        var v1 = await service.GetVersionAsync(published.Route.PublicationId, "v1");
        v1!.AppManifestId.Should().Be("manifest-v1");
        v1.AppBundleArtifactId.Should().Be("bundle-v1");

        var v1ById = await service.GetVersionAsync(published.Route.PublicationId, v1.VersionId);
        v1ById!.Revision.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.GetById)]
    public async Task GetVersion_InvalidSelector_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var act = () => service.GetVersionAsync(published.Route.PublicationId, "not-a-version");
        await act.Should().ThrowAsync<ContentPublicationValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_CreatesPublicLink_ReturnsTokenOnce_StoresHashOnly()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var result = await service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Visibility = ContentPublicationVisibility.Public,
            CreatePublicLink = new ContentPublicLinkRequest { Label = "share", Token = "raw-token-0123456789" },
        }, Actor, null);

        result.CreatedPublicLinkToken.Should().Be("raw-token-0123456789");
        result.CreatedPublicLinkId.Should().NotBeNullOrEmpty();
        result.Detail.Route.Policy.Visibility.Should().Be(ContentPublicationVisibility.Public);
        result.Detail.Route.Policy.PublicLink.Enabled.Should().BeTrue();

        var link = result.Detail.Route.Policy.PublicLink.Links.Should().ContainSingle().Subject;
        link.TokenHash.Should().NotBeNullOrEmpty();
        link.TokenHash.Should().NotContain("raw-token-0123456789");
        ContentPublicationCrypto.TokenMatchesHash("raw-token-0123456789", link.TokenHash!).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_OnPolicyWithNullNestedMembers_DoesNotThrow_AndAppliesDeltas()
    {
        // A publication created from a minimal policy whose nested members deserialize to
        // null must not NRE on a subsequent policy update. Simulate the deserialized state
        // (null embed/share/service/publicLink) explicitly.
        var (service, _) = CreateService();
        var nullNestedPolicy = new ContentPublicationPolicy
        {
            Visibility = ContentPublicationVisibility.Organization,
            Share = null!,
            Embed = null!,
            Service = null!,
            PublicLink = null!,
        };
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Report, RouteSlug = "rpt-smoke", ContentPayload = "a", Policy = nullNestedPolicy },
            Actor,
            null);

        var result = await service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Visibility = ContentPublicationVisibility.Public,
            Embed = new ContentEmbedPolicy { AllowEmbedding = false },
        }, Actor, null);

        result.Detail.Route.Policy.Visibility.Should().Be(ContentPublicationVisibility.Public);
        result.Detail.Route.Policy.Embed.AllowEmbedding.Should().BeFalse();
        result.Detail.Route.Policy.PublicLink.Links.Should().BeEmpty();
        result.CreatedPublicLinkId.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public void Normalize_NullNestedMembers_ReturnsNonNullDefaults()
    {
        var normalized = ContentPublicationPolicyNormalizer.Normalize(new ContentPublicationPolicy
        {
            Visibility = ContentPublicationVisibility.Organization,
            Share = null!,
            Embed = null!,
            Service = null!,
            PublicLink = null!,
        });

        normalized.Visibility.Should().Be(ContentPublicationVisibility.Organization);
        normalized.Share.Should().NotBeNull();
        normalized.Embed.Should().NotBeNull();
        normalized.Service.Should().NotBeNull();
        normalized.PublicLink.Should().NotBeNull();
        normalized.PublicLink.Links.Should().NotBeNull().And.BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public void Normalize_NullPolicy_ReturnsFullyInitializedDefault()
    {
        var normalized = ContentPublicationPolicyNormalizer.Normalize(null);

        normalized.Should().NotBeNull();
        normalized.Share.Should().NotBeNull();
        normalized.Embed.Should().NotBeNull();
        normalized.Service.Should().NotBeNull();
        normalized.PublicLink.Should().NotBeNull();
        normalized.PublicLink.Links.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_WithUndefinedVisibility_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var act = () => service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Visibility = (ContentPublicationVisibility)999,
        }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*visibility*");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_RevokePublicLink_MarksRevoked()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);
        var created = await service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            CreatePublicLink = new ContentPublicLinkRequest { Label = "share" },
        }, Actor, null);

        var revoked = await service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            RevokePublicLinkId = created.CreatedPublicLinkId,
        }, Actor, null);

        revoked.Detail.Route.Policy.PublicLink.Links.Single(l => l.LinkId == created.CreatedPublicLinkId)
            .Revoked.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithUnknownGraphDependency_ThrowsDependencyConflict()
    {
        var (service, _) = CreateService(GraphWith("res.known"));
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.Dataset, RefId = "res.unknown" }],
        };

        var act = () => service.PublishAsync(request, Actor, null);
        (await act.Should().ThrowAsync<ContentPublicationDependencyException>()).Which.StatusCode.Should().Be(409);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithUndefinedDependencyKind_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Dependencies = [new ContentPublicationDependencyRef { Kind = (ContentPublicationDependencyKind)999, RefId = "dep" }],
        };

        var act = () => service.PublishAsync(request, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*dependency.kind*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithKnownGraphDependency_Succeeds()
    {
        var (service, _) = CreateService(GraphWith("res.known"));
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.Dataset, RefId = "res.known" }],
        };

        var detail = await service.PublishAsync(request, Actor, null);
        detail.Versions[0].Dependencies.Should().ContainSingle(d => d.RefId == "res.known");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithPublishedServiceDependency_AndNoStore_ThrowsServiceUnavailable()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.PublishedService, RefId = "svc-1" }],
        };

        var act = () => service.PublishAsync(request, Actor, null);
        (await act.Should().ThrowAsync<ContentPublicationDependencyException>()).Which.StatusCode.Should().Be(503);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithOutOfRangeWgs84Bbox_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            DefaultViewBbox = new ContentPublicationBbox { Crs = "EPSG:4326", MinX = -200, MinY = 0, MaxX = 10, MaxY = 10 },
        };

        var act = () => service.PublishAsync(request, Actor, null);
        await act.Should().ThrowAsync<ContentPublicationValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithOutOfRangeCrs84Bbox_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            DefaultViewBbox = new ContentPublicationBbox { Crs = "CRS84", MinX = 0, MinY = -91, MaxX = 10, MaxY = 10 },
        };

        var act = () => service.PublishAsync(request, Actor, null);
        await act.Should().ThrowAsync<ContentPublicationValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithNonWgs84CrsContaining4326Substring_DoesNotClampToLonLat()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            // "EPSG:43267" merely contains the "4326" digits; it must not be treated as
            // WGS 84 lon/lat, so out-of-lon/lat coordinates are accepted as-is.
            DefaultViewBbox = new ContentPublicationBbox { Crs = "EPSG:43267", MinX = -200, MinY = -500, MaxX = 200, MaxY = 500 },
        };

        var detail = await service.PublishAsync(request, Actor, null);

        detail.Versions[0].DefaultViewBbox!.Crs.Should().Be("EPSG:43267");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithControlCharFrameAncestor_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Policy = new ContentPublicationPolicy
            {
                Embed = new ContentEmbedPolicy
                {
                    AllowEmbedding = true,
                    FrameAncestors = ["https://ok.example", "https://evil\r\nx-injected: 1"],
                },
            },
        };

        var act = () => service.PublishAsync(request, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*frameAncestors*");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_WithControlCharFrameAncestor_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var act = () => service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Embed = new ContentEmbedPolicy { AllowEmbedding = true, FrameAncestors = ["bad\nvalue"] },
        }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*frameAncestors*");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void Version_JsonRoundTrip_PreservesContract()
    {
        var version = new ContentPublicationVersion
        {
            PublicationId = Guid.NewGuid().ToString("D"),
            VersionId = Guid.NewGuid().ToString("D"),
            Revision = 3,
            Kind = ContentPublicationKind.App,
            RouteSlug = "apps/demo",
            RoutePath = "/api/v1/published/apps/demo",
            Policy = new ContentPublicationPolicy { Visibility = ContentPublicationVisibility.Organization },
            DefaultViewBbox = new ContentPublicationBbox { Crs = "EPSG:4326", MinX = -1, MinY = -1, MaxX = 1, MaxY = 1 },
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.Map, RefId = "pkg-1" }],
            CreatedBy = Actor,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var json = JsonSerializer.Serialize(version, ContentPublicationJsonContext.Default.ContentPublicationVersion);
        var round = JsonSerializer.Deserialize(json, ContentPublicationJsonContext.Default.ContentPublicationVersion);

        round.Should().NotBeNull();
        round!.Revision.Should().Be(3);
        round.Kind.Should().Be(ContentPublicationKind.App);
        round.RouteSlug.Should().Be("apps/demo");
        round.Policy.Visibility.Should().Be(ContentPublicationVisibility.Organization);
        round.DefaultViewBbox!.Crs.Should().Be("EPSG:4326");
        round.Dependencies.Should().ContainSingle(d => d.RefId == "pkg-1");
        json.Should().Contain("\"kind\":\"app\"");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void Projection_ToPublishedView_RedactsServerOnlyPolicy()
    {
        var route = new ContentPublicationRouteState
        {
            PublicationId = "pub",
            RouteSlug = "slug",
            RoutePath = "/api/v1/published/slug",
            Kind = ContentPublicationKind.Map,
            ActiveVersionId = "ver",
            ActiveRevision = 1,
            Policy = new ContentPublicationPolicy
            {
                Visibility = ContentPublicationVisibility.Public,
                Access = new AccessPolicy { AllowedRoles = ["secret-role"] },
                Embed = new ContentEmbedPolicy { AllowEmbedding = true, AllowedOrigins = ["https://app.example"] },
                PublicLink = new ContentPublicLinkPolicy { Enabled = true, Links = [new ContentPublicLink { LinkId = "l", TokenHash = "hash", CreatedBy = "u", CreatedAt = DateTimeOffset.UtcNow }] },
            },
            Generation = 1,
            Etag = "\"e\"",
            UpdatedBy = "u",
            UpdatedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var version = new ContentPublicationVersion
        {
            PublicationId = "pub",
            VersionId = "ver",
            Revision = 1,
            Kind = ContentPublicationKind.Map,
            RouteSlug = "slug",
            RoutePath = "/api/v1/published/slug",
            Policy = route.Policy,
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.Dataset, RefId = "res" }],
            CreatedBy = "u",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var view = ContentPublicationProjections.ToPublishedView(route, version, includeDependencies: false);
        var json = JsonSerializer.Serialize(view, ContentPublicationJsonContext.Default.PublishedArtifactView);

        json.Should().NotContain("secret-role");
        json.Should().NotContain("hash");
        view.Embeddable.Should().BeTrue();
        view.AllowedEmbedOrigins.Should().Contain("https://app.example");
        view.Dependencies.Should().BeNull();

        var withDeps = ContentPublicationProjections.ToPublishedView(route, version, includeDependencies: true);
        withDeps.Dependencies.Should().ContainSingle(d => d.RefId == "res");
    }

    internal static (IContentPublicationService Service, IContentPublicationStore Store) CreateService(
        IMetadataV2GraphProvider? graphProvider = null)
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        return (service, store);
    }

    private static StubGraphProvider GraphWith(params string[] resourceIds)
    {
        var graph = new MetadataV2Graph
        {
            Environment = "test",
            Revision = 1,
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = resourceIds
                .Select(id => new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
                    Type = MetadataV2ObjectType.FeatureDataset,
                })
                .ToArray(),
        };
        return new StubGraphProvider(new MetadataV2GraphSnapshot(graph, "etag-test-1", DateTimeOffset.UtcNow));
    }

    private sealed class CountingPublicationStore(IContentPublicationStore inner) : IContentPublicationStore
    {
        public int SingleVersionListCalls { get; private set; }

        public int BatchVersionListCalls { get; private set; }

        public IReadOnlyCollection<string>? LastBatchIds { get; private set; }

        public void ResetCounts()
        {
            SingleVersionListCalls = 0;
            BatchVersionListCalls = 0;
            LastBatchIds = null;
        }

        public Task<ContentPublicationRouteState?> GetRouteByPublicationIdAsync(string publicationId, CancellationToken cancellationToken = default)
            => inner.GetRouteByPublicationIdAsync(publicationId, cancellationToken);

        public Task<ContentPublicationRouteState?> GetRouteBySlugAsync(string routeSlug, CancellationToken cancellationToken = default)
            => inner.GetRouteBySlugAsync(routeSlug, cancellationToken);

        public Task<ContentPublicationVersion?> GetVersionByIdAsync(string publicationId, string versionId, CancellationToken cancellationToken = default)
            => inner.GetVersionByIdAsync(publicationId, versionId, cancellationToken);

        public Task<ContentPublicationVersion?> GetVersionByRevisionAsync(string publicationId, long revision, CancellationToken cancellationToken = default)
            => inner.GetVersionByRevisionAsync(publicationId, revision, cancellationToken);

        public Task<IReadOnlyList<ContentPublicationVersion>> ListVersionsAsync(string publicationId, int limit, CancellationToken cancellationToken = default)
        {
            SingleVersionListCalls++;
            return inner.ListVersionsAsync(publicationId, limit, cancellationToken);
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<ContentPublicationVersion>>> ListVersionsByPublicationIdsAsync(
            IReadOnlyCollection<string> publicationIds,
            int limit,
            CancellationToken cancellationToken = default)
        {
            BatchVersionListCalls++;
            LastBatchIds = publicationIds;
            return inner.ListVersionsByPublicationIdsAsync(publicationIds, limit, cancellationToken);
        }

        public Task<(IReadOnlyList<ContentPublicationRouteState> Routes, int Total)> ListRoutesAsync(
            ContentPublicationLifecycle? lifecycle,
            int offset,
            int limit,
            CancellationToken cancellationToken = default)
            => inner.ListRoutesAsync(lifecycle, offset, limit, cancellationToken);

        public Task<long> GetMaxRevisionAsync(string publicationId, CancellationToken cancellationToken = default)
            => inner.GetMaxRevisionAsync(publicationId, cancellationToken);

        public Task<IReadOnlyDictionary<string, ContentPublicationRouteState>> GetLatestRouteStatesBySourceContentIdsAsync(
            IReadOnlyCollection<string> sourceContentIds,
            CancellationToken cancellationToken = default)
            => inner.GetLatestRouteStatesBySourceContentIdsAsync(sourceContentIds, cancellationToken);

        public Task AppendVersionAndSetRouteAsync(
            ContentPublicationVersion version,
            ContentPublicationRouteState routeState,
            ContentPublicationEvent auditEvent,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
            => inner.AppendVersionAndSetRouteAsync(version, routeState, auditEvent, expectedEtag, cancellationToken);

        public Task SetRouteAsync(
            ContentPublicationRouteState routeState,
            ContentPublicationEvent auditEvent,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
            => inner.SetRouteAsync(routeState, auditEvent, expectedEtag, cancellationToken);

        public Task<IReadOnlyList<ContentPublicationEvent>> ListEventsAsync(string publicationId, int limit, CancellationToken cancellationToken = default)
            => inner.ListEventsAsync(publicationId, limit, cancellationToken);
    }

    private sealed class StubGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot.Revision == revision ? snapshot : null);
    }
}
