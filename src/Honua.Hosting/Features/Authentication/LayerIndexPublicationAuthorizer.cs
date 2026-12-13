// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Authentication;

internal readonly record struct LayerIndexAuthContext(
    IMetadataV2GraphProvider GraphProvider,
    ILayerAccessAuthorizer Authorizer,
    int LayerId);

internal readonly record struct PublicationAuthTarget(
    MetadataV2GraphSnapshot Snapshot,
    ILayerAccessAuthorizer Authorizer,
    System.Collections.Immutable.ImmutableArray<MetadataV2Layer> Publications);

internal static class LayerIndexPublicationAuthorizer
{
    internal static async Task<IResult?> AuthorizeQueryAsync(
        HttpContext context,
        LayerIndexAuthContext target,
        CancellationToken cancellationToken)
    {
        var snapshot = await target.GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publications = ResolveTargetPublications(snapshot, target.LayerId);
        if (publications.IsDefaultOrEmpty)
        {
            return StandardErrorHelpers.CreateForbidden(context, "Access to this resource is forbidden.");
        }

        return await AuthorizeEachQueryAsync(
                context,
                new PublicationAuthTarget(snapshot, target.Authorizer, publications),
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Every publication must allow the query; the caller resolves them from one snapshot.
    internal static async Task<IResult?> AuthorizeEachQueryAsync(
        HttpContext context,
        PublicationAuthTarget target,
        CancellationToken cancellationToken)
    {
        var snapshot = target.Snapshot;
        AccessDecision? denial = null;
        foreach (var publication in target.Publications)
        {
            var resource = snapshot.ResolveResource(publication);
            var access = resource is null
                ? AccessDecision.Forbidden()
                : await target.Authorizer
                    .AuthorizePublicationAsync(
                        context.User,
                        publication,
                        resource,
                        snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId),
                        AuthorizationOperation.Query,
                        cancellationToken)
                    .ConfigureAwait(false);
            if (!access.IsAllowed && denial is not { RequiresAuthentication: true })
            {
                denial = access;
            }
        }

        return denial is { } denied ? CreateDeniedResult(context, denied) : null;
    }

    private static System.Collections.Immutable.ImmutableArray<MetadataV2Layer> ResolveTargetPublications(
        MetadataV2GraphSnapshot snapshot,
        int layerId)
    {
        var hasByStorage = snapshot.Index.RoutablePublicationsByStorageLayerId.TryGetValue(layerId, out var byStorage)
            && !byStorage.IsDefaultOrEmpty;
        var hasByIndex = snapshot.Index.RoutablePublicationsByLayerIndex.TryGetValue(layerId, out var byIndex)
            && !byIndex.IsDefaultOrEmpty;

        if (!hasByStorage)
        {
            return hasByIndex ? byIndex : default;
        }

        if (!hasByIndex)
        {
            return byStorage;
        }

        var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<MetadataV2Layer>(byStorage.Length + byIndex.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var publication in byStorage)
        {
            if (seen.Add(publication.Metadata.Id))
            {
                builder.Add(publication);
            }
        }

        foreach (var publication in byIndex)
        {
            if (seen.Add(publication.Metadata.Id))
            {
                builder.Add(publication);
            }
        }

        return builder.ToImmutable();
    }

    private static IResult CreateDeniedResult(HttpContext context, AccessDecision access)
    {
        if (!access.RequiresAuthentication)
        {
            return StandardErrorHelpers.CreateForbidden(context, "Access to this resource is forbidden.");
        }

        AccessPolicyHelpers.AppendAuthenticationChallenge(context);
        return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to access this resource.");
    }
}
