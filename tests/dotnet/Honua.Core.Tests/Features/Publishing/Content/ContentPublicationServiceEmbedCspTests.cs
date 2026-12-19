// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Publishing.Content;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ContentPublicationServiceEmbedCspTests
{
    private const string Actor = "tester";

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithSemicolonInFrameAncestor_ThrowsValidation()
    {
        var (service, _) = ContentPublicationServiceTests.CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Policy = new ContentPublicationPolicy
            {
                Embed = new ContentEmbedPolicy
                {
                    AllowEmbedding = true,
                    FrameAncestors = ["'self';script-src'unsafe-inline'"],
                },
            },
        };

        var act = () => service.PublishAsync(request, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*frameAncestors*");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task UpdatePolicy_WithCommaInFrameAncestor_ThrowsValidation()
    {
        var (service, _) = ContentPublicationServiceTests.CreateService();
        var published = await service.PublishAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "map" }, Actor, null);

        var act = () => service.UpdatePolicyAsync(published.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Embed = new ContentEmbedPolicy { AllowEmbedding = true, FrameAncestors = ["https://ok.example,default-src*"] },
        }, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*frameAncestors*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task Publish_WithSemicolonInAllowedOrigin_ThrowsValidation()
    {
        var (service, _) = ContentPublicationServiceTests.CreateService();
        var request = new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "map",
            Policy = new ContentPublicationPolicy
            {
                Embed = new ContentEmbedPolicy
                {
                    AllowEmbedding = true,
                    AllowedOrigins = ["https://ok.example;evil"],
                },
            },
        };

        var act = () => service.PublishAsync(request, Actor, null);

        await act.Should().ThrowAsync<ContentPublicationValidationException>()
            .WithMessage("*allowedOrigins*");
    }
}
