// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Publishing.Content;

public sealed partial class ContentPublicationServiceTests
{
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

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task Republish_TitleOnlyOnReferenceOnlyApp_PreservesReferencesAndContentHash()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest
            {
                Kind = ContentPublicationKind.App,
                RouteSlug = "ref-only-app",
                Title = "Original",
                SourceContentId = "source-a",
                SourcePackageId = "package-a",
                ContentVersionId = "version-a",
                AppManifestId = "manifest-v1",
                AppBundleArtifactId = "bundle-v1",
                ContentHash = "hash-v1",
            },
            Actor,
            null);

        await service.RepublishAsync(
            published.Route.PublicationId,
            new RepublishContentRequest { Title = "Renamed" },
            Actor,
            null);

        var renamed = await service.GetVersionAsync(published.Route.PublicationId, "2");
        renamed!.Title.Should().Be("Renamed");
        renamed.ContentPayload.Should().BeNull();
        renamed.SourceContentId.Should().Be("source-a");
        renamed.SourcePackageId.Should().Be("package-a");
        renamed.ContentVersionId.Should().Be("version-a");
        renamed.AppManifestId.Should().Be("manifest-v1");
        renamed.AppBundleArtifactId.Should().Be("bundle-v1");
        renamed.ContentHash.Should().Be("hash-v1");
    }
}
