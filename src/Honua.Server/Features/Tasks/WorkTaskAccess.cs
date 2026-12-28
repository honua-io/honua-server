// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Assets;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Assets;

namespace Honua.Server.Features.Tasks;

internal static class WorkTaskAccess
{
    private static readonly object RequestCacheKey = new();
    private static readonly object AssetVisibilityCacheKey = new();

    public static async Task<AssetServiceGrant> RequireAsync(HttpContext context, string? serviceId, Guid? profileId)
    {
        if (context.Items[RequestCacheKey] is not Dictionary<(string?, Guid?), AssetServiceGrant> cache)
        {
            cache = [];
            context.Items[RequestCacheKey] = cache;
        }

        var key = (serviceId, profileId);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var grant = await ResolveAsync(context, serviceId, profileId).ConfigureAwait(false);
        cache[key] = grant;
        return grant;
    }

    private static async Task<AssetServiceGrant> ResolveAsync(HttpContext context, string? serviceId, Guid? profileId)
    {
        var grant = await AssetServiceAccess.ResolveServiceAsync(context, serviceId).ConfigureAwait(false);
        if (grant.Denied is not null)
        {
            return grant;
        }

        if (profileId is Guid id)
        {
            return await RequireProfileAsync(context, grant, id).ConfigureAwait(false);
        }

        var denied = await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(
            context, grant.Service!, context.RequestAborted).ConfigureAwait(false);
        return denied is null ? grant : AssetServiceGrant.Deny(denied);
    }

    private static async Task<AssetServiceGrant> RequireProfileAsync(HttpContext context, AssetServiceGrant grant, Guid profileId)
    {
        var profiles = context.RequestServices.GetRequiredService<IAssetProfileStore>();
        var profile = await profiles.GetAsync(profileId, context.RequestAborted).ConfigureAwait(false);
        if (profile is null || !AssetServiceAccess.Matches(grant.Service!, profile.ServiceId))
        {
            return Missing(context);
        }

        return await AssetServiceAccess.RequireLayerEditorAsync(context, grant, profile.LayerId).ConfigureAwait(false);
    }

    public static async Task<WorkTaskListGrant> RequireListAsync(HttpContext context, string? serviceId)
    {
        var grant = await AssetServiceAccess.ResolveServiceAsync(context, serviceId).ConfigureAwait(false);
        if (grant.Denied is not null)
        {
            return new() { Grant = grant };
        }

        var serviceDenied = await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(
            context, grant.Service!, context.RequestAborted).ConfigureAwait(false);
        var allowedLayers = await AssetServiceAccess.AuthorizedLayerIdsAsync(context, grant).ConfigureAwait(false);
        if (serviceDenied is not null && allowedLayers.Length == 0)
        {
            return new() { Grant = AssetServiceGrant.Deny(serviceDenied) };
        }

        return new() { Grant = grant, IncludeAssetless = serviceDenied is null, AllowedLayerIds = allowedLayers };
    }

    public static async Task<bool> IsAssetVisibleAsync(HttpContext context, WorkTask task)
    {
        if (task.ProfileId is not Guid profileId || string.IsNullOrWhiteSpace(task.AssetId))
        {
            return true;
        }

        if (context.Items[AssetVisibilityCacheKey] is not Dictionary<(string, Guid, string), bool> cache)
        {
            cache = [];
            context.Items[AssetVisibilityCacheKey] = cache;
        }

        var key = (task.ServiceId, profileId, task.AssetId);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var visible = await CheckAssetVisibleAsync(context, task, profileId).ConfigureAwait(false);
        cache[key] = visible;
        return visible;
    }

    private static async Task<bool> CheckAssetVisibleAsync(HttpContext context, WorkTask task, Guid profileId)
    {
        var profiles = context.RequestServices.GetRequiredService<IAssetProfileStore>();
        var profile = await profiles.GetAsync(profileId, context.RequestAborted).ConfigureAwait(false);
        if (profile is null)
        {
            return false;
        }

        var layerResolver = context.RequestServices.GetRequiredService<IFormTargetMetadataResolver>();
        var target = await layerResolver.ResolveAsync(
            new FormTargetDefinition { ServiceId = profile.ServiceId, LayerId = profile.LayerId },
            context.RequestAborted).ConfigureAwait(false);
        if (target is not { Snapshot: { }, Service: { }, Publication: { }, Resource: { }, StorageLayerId: int })
        {
            return false;
        }

        var reader = context.RequestServices.GetRequiredService<WorkTaskAssetReader>();
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(target.Publication);
        var lookup = await reader.FindUniqueAsync(
            (target.Snapshot!, target),
            (profile, task.AssetId!, null),
            context.RequestAborted).ConfigureAwait(false);
        return lookup.ErrorMessage is null;
    }

    private static AssetServiceGrant Missing(HttpContext context)
        => AssetServiceGrant.Deny(ProblemDetailsHelpers.CreateAdminProblem(
            context, StatusCodes.Status404NotFound, "The task target was not found."));
}

internal sealed record WorkTaskListGrant
{
    public required AssetServiceGrant Grant { get; init; }
    public bool IncludeAssetless { get; init; }
    public int[] AllowedLayerIds { get; init; } = [];
}
