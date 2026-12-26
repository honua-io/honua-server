// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.Ogc.Api.Features;

internal static class CollectionEditability
{
    private static readonly AuthorizationOperation[] EditOperations =
    [
        AuthorizationOperation.Insert,
        AuthorizationOperation.Update,
        AuthorizationOperation.Delete
    ];

    internal static async Task<bool> IsEditableAsync(
        HttpContext context,
        OgcCollectionCacheEntry entry,
        CancellationToken cancellationToken)
    {
        if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                context, entry.Resource, cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }

        foreach (var operation in EditOperations)
        {
            if (LayerValidationHelpers.FindUndeclaredEditCapability(entry.Service, entry.Publication, operation) is not null)
            {
                continue;
            }

            if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, entry.Resource, entry.Service, operation, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context, entry.Resource, entry.Service, operation, cancellationToken).ConfigureAwait(false);
            if (rbacError is null)
            {
                return true;
            }
        }

        return false;
    }

    internal static async Task<Dictionary<string, bool>> ResolveMapAsync(
        HttpContext context,
        IReadOnlyList<(Core.Features.Metadata.Domain.V2.MetadataV2Layer Publication, Core.Features.Metadata.Domain.V2.MetadataV2Service Service, Core.Features.Metadata.Domain.V2.MetadataV2Object Resource)> visiblePublications,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, bool>(visiblePublications.Count, StringComparer.Ordinal);
        foreach (var (pub, svc, res) in visiblePublications)
        {
            result[pub.Metadata.Id] = await IsEditableAsync(
                context, new OgcCollectionCacheEntry(pub, svc, res), cancellationToken).ConfigureAwait(false);
        }

        return result;
    }
}
