// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Publishing.Content;

public sealed partial class ContentPublicationServiceTests
{
    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_RevokeAndCreatePublicLinkTogether_DoesNotDropRevocationEvent()
    {
        var (service, store) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "rotate-map" }, Actor, null);
        var first = await service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            CreatePublicLink = new ContentPublicLinkRequest { Label = "first" },
        }, Actor, null);

        var act = () => service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            RevokePublicLinkId = first.CreatedPublicLinkId,
            CreatePublicLink = new ContentPublicLinkRequest { Label = "second" },
        }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>();
        var events = await store.ListEventsAsync(published.Route.PublicationId, 50);
        events.Should().NotContain(e => e.Operation == ContentPublicationOperation.PublicLinkCreate && e.Sequence > 2);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_DisablePublicLinksAndCreatePublicLinkTogether_ThrowsValidation()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "disable-create-map" }, Actor, null);

        var act = () => service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            PublicLinkEnabled = false,
            CreatePublicLink = new ContentPublicLinkRequest { Label = "conflict" },
        }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_CreatePublicLinkAfterRevokingHundredPriorLinks_Succeeds()
    {
        var (service, _) = CreateService();
        var published = await service.PublishAsync(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "rotate-100-map" }, Actor, null);
        var publicationId = published.Route.PublicationId;

        const int maxPublicLinksPerRoute = 100;
        for (var i = 0; i < maxPublicLinksPerRoute; i++)
        {
            var created = await service.UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest
            {
                CreatePublicLink = new ContentPublicLinkRequest { Label = $"link-{i}" },
            }, Actor, null);
            await service.UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest
            {
                RevokePublicLinkId = created.CreatedPublicLinkId,
            }, Actor, null);
        }

        var next = await service.UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest
        {
            CreatePublicLink = new ContentPublicLinkRequest { Label = "link-101" },
        }, Actor, null);

        next.CreatedPublicLinkId.Should().NotBeNullOrEmpty();
        next.Detail.Route.Policy.PublicLink.Links.Count(l => !l.Revoked).Should().Be(1);
    }
}
