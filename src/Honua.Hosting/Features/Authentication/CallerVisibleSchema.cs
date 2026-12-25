// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Authentication;

// The schema a caller may see: the caller's masked fields are marked hidden, so every listing that omits hidden fields omits them too.
// A relationship joins on its key fields, so it is withdrawn when the caller may not see the key on either side.
internal static class CallerVisibleSchema
{
    public static async Task<MetadataV2Object> HideMaskedFieldsAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);
        var visible = await HideCallerMasksAsync(context, resource, cancellationToken).ConfigureAwait(false);
        return await WithoutRelationshipsOnHiddenKeysAsync(context, visible, cancellationToken).ConfigureAwait(false);
    }

    // Null when the caller is refused the layer, so a listing of several layers leaves it out and still lists the rest.
    public static async Task<MetadataV2Object?> HideMaskedFieldsUnlessRefusedAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        try
        {
            return await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException)
        {
            return null;
        }
    }

    public static async Task<IReadOnlySet<string>> ReadableResourceIdsAsync(
        HttpContext context, IEnumerable<MetadataV2Object> resources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var readable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            if (await HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken).ConfigureAwait(false) is not null)
            {
                readable.Add(resource.Metadata.Id);
            }
        }

        return readable;
    }

    private static async Task<MetadataV2Object> HideCallerMasksAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IFieldMaskSource>() is not { } masks)
        {
            return resource;
        }

        var masked = await masks.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
        return resource.WithSchemaFieldsHidden(masked);
    }

    private static async Task<MetadataV2Object> WithoutRelationshipsOnHiddenKeysAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        if (resource.Relationships.Count == 0)
        {
            return resource;
        }

        var visible = new List<MetadataV2Relationship>(resource.Relationships.Count);
        foreach (var relationship in resource.Relationships)
        {
            if (!resource.IsHiddenSchemaField(relationship.OriginField)
                && !await IsHiddenOnRelatedResourceAsync(context, relationship, cancellationToken).ConfigureAwait(false))
            {
                visible.Add(relationship);
            }
        }

        return visible.Count == resource.Relationships.Count ? resource : resource with { Relationships = visible };
    }

    private static async Task<bool> IsHiddenOnRelatedResourceAsync(
        HttpContext context, MetadataV2Relationship relationship, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IMetadataV2GraphProvider>() is not { } graph)
        {
            return false;
        }

        var snapshot = await graph.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ResourcesById.TryGetValue(relationship.RelatedResourceId, out var related))
        {
            return false;
        }

        try
        {
            var visibleRelated = await HideCallerMasksAsync(context, related, cancellationToken).ConfigureAwait(false);
            return visibleRelated.IsHiddenSchemaField(relationship.DestinationField);
        }
        catch (ResourceAccessDeniedException)
        {
            // The related layer is refused to this caller, so the relationship is withheld rather than failing the origin layer.
            return true;
        }
    }
}
