// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Publishing.Content.Domain;

namespace Honua.Core.Features.Publishing.Content.Services;

public sealed partial class ContentPublicationService
{
    private static void ValidatePublicLinkMutations(UpdatePublicationPolicyRequest request)
    {
        if (request.CreatePublicLink is null)
        {
            return;
        }

        if (request.RevokePublicLinkId is { Length: > 0 })
        {
            throw new ContentPublicationValidationException(
                "Cannot revoke and create a public link in the same policy update.",
                code: "publication.publicLink.conflictingMutations",
                path: "/createPublicLink");
        }

        if (request.PublicLinkEnabled == false)
        {
            throw new ContentPublicationValidationException(
                "Cannot disable public links while creating a public link.",
                code: "publication.publicLink.disabledWithCreate",
                path: "/publicLinkEnabled");
        }
    }

    private static void EnsurePublicLinkCapacity(List<ContentPublicLink> links, DateTimeOffset now)
    {
        var activeCount = links.Count(l => IsActivePublicLink(l, now));
        if (activeCount >= MaxPublicLinksPerRoute)
        {
            throw new ContentPublicationValidationException(
                $"A publication route supports at most {MaxPublicLinksPerRoute} active public links.",
                code: "publication.publicLink.create.limitExceeded",
                path: "/createPublicLink");
        }

        while (links.Count >= MaxPublicLinksPerRoute)
        {
            var inactiveIndex = links.FindIndex(l => !IsActivePublicLink(l, now));
            if (inactiveIndex < 0)
            {
                break;
            }

            links.RemoveAt(inactiveIndex);
        }
    }

    private static bool IsActivePublicLink(ContentPublicLink link, DateTimeOffset now)
        => !link.Revoked && (!link.ExpiresAt.HasValue || link.ExpiresAt.Value > now);
}
