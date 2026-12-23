// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Tasks;

internal sealed class WorkTaskAssetGeometry(WorkTaskAssetReader assetReader)
{
    private const int Wgs84 = 4326;

    public async Task<WorkTaskLocation> LocateAsync(
        (MetadataV2GraphSnapshot Snapshot, FormTargetMetadataResolution Target) resolution,
        (AssetProfile Profile, string AssetId, ClaimsPrincipal User) asset,
        CancellationToken cancellationToken)
    {
        return await assetReader.AuthorizeAsync(resolution.Target, (asset.User, AuthorizationOperation.Query), cancellationToken)
            .ConfigureAwait(false)
            ? await CopyAsync(resolution, (asset.Profile, asset.AssetId), cancellationToken).ConfigureAwait(false)
            : WorkTaskLocation.Fail("assetId", "No asset with this ID exists on the layer.");
    }

    public async Task<WorkTaskLocation> CopyAsync(
        (MetadataV2GraphSnapshot Snapshot, FormTargetMetadataResolution Target) resolution,
        (AssetProfile Profile, string AssetId) asset,
        CancellationToken cancellationToken)
    {
        var srid = resolution.Target.Resource!.ReadSrid() ?? Wgs84;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resolution.Target.Publication);
        var lookup = await assetReader.FindUniqueAsync(resolution, (asset.Profile, asset.AssetId, srid), cancellationToken)
            .ConfigureAwait(false);
        if (lookup.ErrorMessage is { } error)
        {
            return WorkTaskLocation.Fail("assetId", error);
        }

        return lookup.Feature is { Geometry: { Length: > 0 } wkb }
            ? WorkTaskLocation.FromAsset(wkb, srid, lookup.CanonicalId!)
            : WorkTaskLocation.Fail("assetId", "The asset has no geometry.");
    }
}
