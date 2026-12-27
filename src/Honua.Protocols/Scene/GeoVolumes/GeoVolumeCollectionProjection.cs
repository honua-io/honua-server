// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Licensing;
using Honua.Protocols.Ogc.Common;
using Honua.Scene;
using Honua.Scene.Grpc;

namespace Honua.Protocols.Scene.GeoVolumes;

internal sealed class GeoVolumeCollectionProjection
{
    internal const string I3sMediaType = "application/vnd.esri.i3s.json";

    private const string Crs84h = "http://www.opengis.net/def/crs/OGC/0/CRS84h";
    private const string I3sCapabilityKey = "serve.i3s-scene";

    // This alias answers an unentitled request with HTTP 402; the GeoServices path wraps it in an HTTP 200 envelope.
    private const string I3sLayerSuffix = "/SceneServer/layers/0";

    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly string _baseUrl;

    internal GeoVolumeCollectionProjection(IServiceProvider services, string baseUrl)
    {
        _services = services;
        _configuration = services.GetRequiredService<IConfiguration>();
        _baseUrl = baseUrl;
        ServesThreeDTiles = SceneCanonicalPolicy.IsSceneServingCapabilityEnabled(_configuration);
        ServesI3s = CapabilityFlagOptions.IsExperimentalEnabled(_configuration, I3sCapabilityKey)
            && LicenseGate.IsEntitlementActive(services, I3sCapabilityKey);
    }

    internal bool ServesThreeDTiles { get; }

    internal bool ServesI3s { get; }

    // A scene without a valid three-dimensional extent or a servable encoding is not a 3D GeoVolume.
    internal GeoVolumeCollection? TryProject(ResolvedScene scene)
    {
        if (scene.Extent is not { ZMin: { } bottom, ZMax: { } top } extent
            || !HasValidBounds(extent, bottom, top))
        {
            return null;
        }

        var accessLinks = BuildAccessLinks(scene);
        if (accessLinks.Length == 0)
        {
            return null;
        }

        return new GeoVolumeCollection
        {
            Id = scene.Id,
            Title = scene.Name,
            Description = scene.Description,
            Extent = new Extent
            {
                Spatial = new SpatialExtent
                {
                    BoundingBox = [[extent.XMin, extent.YMin, bottom, extent.XMax, extent.YMax, top]],
                    Crs = Crs84h,
                },
            },
            Crs = [Crs84h],
            Links = [Link.Create(CollectionUrl(scene.Id), RelationTypes.Self, MediaTypes.Json, scene.Name), .. accessLinks],
        };
    }

    internal string CollectionUrl(string sceneId)
        => $"{_baseUrl}{GeoVolumesEndpoints.CollectionsPath}/{Uri.EscapeDataString(sceneId)}";

    private ImmutableArray<Link> BuildAccessLinks(ResolvedScene scene)
    {
        var links = ImmutableArray.CreateBuilder<Link>();
        var entry = SceneCatalog.ToEntry(scene);
        if (PermitsThreeDTiles(scene, entry)
            && SceneCatalog.ResolveEndpoints(entry, _baseUrl).TilesetUrl is { } tilesetUrl)
        {
            links.Add(Link.Create(tilesetUrl, RelationTypes.GeoVolumesAccess, MediaTypes.Json, $"{scene.Name}: 3D Tiles"));
        }

        if (PermitsI3s(scene))
        {
            links.Add(Link.Create(
                SceneUrls.AbsoluteSceneUrl(_baseUrl, scene.Id, I3sLayerSuffix),
                RelationTypes.GeoVolumesAccess,
                I3sMediaType,
                $"{scene.Name}: I3S"));
        }

        return links.ToImmutable();
    }

    private bool PermitsThreeDTiles(ResolvedScene scene, SceneCatalogEntry entry)
        => SceneCanonicalPolicy.EvaluateThreeDTilesDelivery(new SceneDeliveryPolicyInput
        {
            Entry = entry,
            EditionGate = scene.Record?.EditionGate,
            Configuration = _configuration,
            Services = _services,
        }).Permitted;

    private static bool HasValidBounds(SceneExtent extent, double bottom, double top)
        => double.IsFinite(extent.XMin)
            && double.IsFinite(extent.YMin)
            && double.IsFinite(extent.XMax)
            && double.IsFinite(extent.YMax)
            && double.IsFinite(bottom)
            && double.IsFinite(top)
            && extent.XMin is >= -180d and <= 180d
            && extent.XMax is >= -180d and <= 180d
            && extent.YMin is >= -90d and <= 90d
            && extent.YMax is >= -90d and <= 90d
            && extent.YMin <= extent.YMax
            && bottom <= top;

    // The I3S encoder produces 3D Object nodes from hosted 3D Tiles only.
    private bool PermitsI3s(ResolvedScene scene)
        => ServesI3s
            && scene.ServingFormat == SceneServingFormat.ThreeDTiles
            && scene.Record is { DatasetType: SceneDatasetType.HostedTiles } record
            && scene.ContentKind is not (SceneContentKind.PointCloud or SceneContentKind.Terrain)
            && SceneCanonicalPolicy.IsEditionGateSatisfied(_services, record.EditionGate);
}
