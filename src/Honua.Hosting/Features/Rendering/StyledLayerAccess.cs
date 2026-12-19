// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Rendering;

// A style that is a layer's own style is read under that layer's metadata policy; a standalone catalog style has none.
internal static class StyledLayerAccess
{
    public static async Task<bool> CanReadAsync(HttpContext context, string styleId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var snapshot = await CurrentSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        return snapshot is null
            || await IsStyleReadableAsync(new StyleReadScope(context, snapshot), styleId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<OgcStyleSummary>> ReadableAsync(
        HttpContext context, IReadOnlyList<OgcStyleSummary> styles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(styles);
        var snapshot = await CurrentSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return styles;
        }

        var scope = new StyleReadScope(context, snapshot);
        var readable = new List<OgcStyleSummary>(styles.Count);
        foreach (var style in styles)
        {
            if (await IsStyleReadableAsync(scope, style.StyleId, cancellationToken).ConfigureAwait(false))
            {
                readable.Add(style);
            }
        }

        return readable;
    }

    // The service of the layer's primary routable publication, whose grants and tenant govern the layer.
    public static MetadataV2Service? PublishingService(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        var publication = snapshot.Graph.Publications
            .Where(candidate => snapshot.ResolveResource(candidate)?.Metadata.Id == resource.Metadata.Id)
            .Where(snapshot.IsRoutable)
            .OrderByDescending(candidate => candidate.IsPrimary)
            .FirstOrDefault();
        return publication is not null && snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
            ? service
            : null;
    }

    private sealed record StyleReadScope(HttpContext Context, MetadataV2GraphSnapshot Snapshot);

    private static async Task<bool> IsStyleReadableAsync(StyleReadScope scope, string styleId, CancellationToken cancellationToken)
    {
        var (context, snapshot) = scope;
        var resource = StyleDocumentWithheldFields.ResolveStyledResource(snapshot, styleId);
        if (resource is null)
        {
            return true;
        }

        var service = PublishingService(snapshot, resource);
        if (!TenantScopeHelpers.IsTenantVisible(context, resource, service))
        {
            return false;
        }

        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            context, resource, service, AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
        return decision.IsAllowed
            && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken)
                .ConfigureAwait(false) is not null;
    }

    private static async Task<MetadataV2GraphSnapshot?> CurrentSnapshotAsync(HttpContext context, CancellationToken cancellationToken)
        => context.RequestServices.GetService<IMetadataV2GraphProvider>() is { } graphProvider
            ? await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false)
            : null;
}
