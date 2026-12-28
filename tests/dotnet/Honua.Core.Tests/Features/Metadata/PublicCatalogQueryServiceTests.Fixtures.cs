// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Tests.Features.Portal;

namespace Honua.Core.Tests.Features.Metadata;

internal static class PublicCatalogTestFixtures
{
    internal const string BaseUrl = "https://catalog.example.test";
    internal const string EntitledRole = "gis-analyst";

    internal static PublicCatalogQueryService CreateService()
        => new(PortalItemProjectorTests.CreateTestProjection());

    internal static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());

    internal static ClaimsPrincipal SignedIn(params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "user-1") };
        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }

    internal static MetadataV2GraphSnapshot BuildRichGraphSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "graph-1", Name = "test" },
            Folders = BuildFolders(),
            Resources = BuildResources(),
            StorageBindings = BuildStorageBindings(),
            Services = BuildServices(),
            Publications = BuildPublications(),
        };

        return new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
    }

    private static MetadataV2Folder[] BuildFolders() =>
    [
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "folder-open",
                Name = "OpenData",
                Title = "Open Data",
                Publisher = "City GIS",
            },
        },
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "folder-restricted",
                Name = "RestrictedOps",
                Title = "Restricted Operations",
                Publisher = "Security Team",
            },
        },
    ];

    private static MetadataV2Object[] BuildResources() =>
    [
        .. BuildPublicResources(),
        .. BuildProtectedResources(),
    ];

    private static MetadataV2Object[] BuildPublicResources() =>
    [
        BuildResource(new ResourceSpec
        {
            Id = "res-parcels",
            Name = "parcels",
            Title = "City Parcels",
            Publisher = "City GIS",
            Tags = ["cadastre", "land"],
            Bbox = new MetadataV2Bbox { West = -122.5, South = 37.7, East = -122.3, North = 37.85 },
            Temporal = TimeRange(new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2025, 12, 31, 0, 0, 0, TimeSpan.Zero)),
            Policy = new AccessPolicy { AllowAnonymous = true },
        }),
        BuildResource(new ResourceSpec
        {
            Id = "res-hidden",
            Name = "internal_grid",
            Title = "Internal Grid",
            Publisher = "City GIS",
            Tags = ["internal"],
            Bbox = new MetadataV2Bbox { West = -122.5, South = 37.7, East = -122.3, North = 37.85 },
            Policy = new AccessPolicy { AllowAnonymous = true },
        }),
    ];

    private static MetadataV2Object[] BuildProtectedResources() =>
    [
        BuildResource(new ResourceSpec
        {
            Id = "res-org",
            Name = "staff_assets",
            Title = "Staff Assets",
            Publisher = "Ops Team",
            Tags = ["operations"],
            Bbox = new MetadataV2Bbox { West = -121.0, South = 38.0, East = -120.5, North = 38.5 },
            Temporal = TimeRange(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero)),
            Policy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [] },
        }),
        BuildResource(new ResourceSpec
        {
            Id = "res-restricted",
            Name = "classified_zones",
            Title = "Classified Zones",
            Publisher = "Security Team",
            Tags = ["restricted-tag"],
            Bbox = new MetadataV2Bbox { West = -74.1, South = 40.6, East = -73.8, North = 40.9 },
            Temporal = TimeRange(new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2024, 12, 31, 0, 0, 0, TimeSpan.Zero)),
            Policy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] },
        }),
    ];

    private static MetadataV2StorageBinding[] BuildStorageBindings() =>
    [
        Binding("bind-parcels", "res-parcels", 10),
        Binding("bind-hidden", "res-hidden", 11),
        Binding("bind-org", "res-org", 12),
        Binding("bind-restricted", "res-restricted", 13),
    ];

    private static MetadataV2Service[] BuildServices() =>
    [
        BuildOpenParcelsService(),
        BuildOrgAssetsService(),
        BuildRestrictedZonesService(),
        BuildHiddenOnlyService(),
    ];

    private static MetadataV2Service BuildOpenParcelsService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "svc-open",
            Name = "open_parcels",
            Title = "Open Parcels Service",
            Description = "Public cadastral layers for civic mapping.",
            Publisher = "City GIS",
            Tags = ["civic"],
            CreatedAt = new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
        },
        FolderId = "folder-open",
        PublicName = "OpenParcels",
        ServiceType = MetadataV2ServiceType.OgcApiFeatures,
        Protocols =
        [
            ServiceProtocols.FeatureServer,
            ServiceProtocols.MapServer,
            ServiceProtocols.VectorTileServer,
            ServiceProtocols.OgcFeatures,
            ServiceProtocols.OgcApiTiles,
            ServiceProtocols.OgcApiMaps,
            ServiceProtocols.Wms,
            ServiceProtocols.Wmts,
            ServiceProtocols.Wfs20,
            ServiceProtocols.Stac,
        ],
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        LayerIds = ["pub-parcels", "pub-hidden"],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Service BuildOrgAssetsService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "svc-org",
            Name = "org_assets",
            Title = "Organization Assets",
            Publisher = "Ops Team",
            Tags = ["internal-ops"],
            CreatedAt = new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
        },
        FolderId = "folder-open",
        PublicName = "OrgAssets",
        ServiceType = MetadataV2ServiceType.OgcApiFeatures,
        Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures],
        AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [] },
        LayerIds = ["pub-org"],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Service BuildRestrictedZonesService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "svc-restricted",
            Name = "restricted_zones",
            Title = "Restricted Zones Service",
            Publisher = "Security Team",
            Tags = ["classified"],
            CreatedAt = new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2025, 5, 1, 0, 0, 0, TimeSpan.Zero),
        },
        FolderId = "folder-restricted",
        PublicName = "RestrictedZones",
        ServiceType = MetadataV2ServiceType.OgcApiFeatures,
        Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.Wms],
        AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] },
        LayerIds = ["pub-restricted"],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Service BuildHiddenOnlyService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "svc-hidden-only",
            Name = "hidden_only",
            Title = "Hidden Only Service",
            Publisher = "City GIS",
        },
        PublicName = "HiddenOnly",
        ServiceType = MetadataV2ServiceType.OgcApiFeatures,
        Protocols = [ServiceProtocols.FeatureServer],
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        LayerIds = ["pub-hidden-only"],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Layer[] BuildPublications() =>
    [
        .. BuildOpenServicePublications(),
        .. BuildProtectedAndHiddenPublications(),
    ];

    private static MetadataV2Layer[] BuildOpenServicePublications() =>
    [
        BuildLayer(new LayerSpec
        {
            Id = "pub-parcels",
            Name = "parcels",
            Publisher = "City GIS",
            DatasetId = "res-parcels",
            ServiceId = "svc-open",
            BindingId = "bind-parcels",
            LayerIndex = 0,
            IsPrimary = true,
            Advertised = true,
            DisabledProtocols = [ServiceProtocols.Wfs20],
        }),
        BuildLayer(new LayerSpec
        {
            Id = "pub-hidden",
            Name = "internal_grid",
            DatasetId = "res-hidden",
            ServiceId = "svc-open",
            BindingId = "bind-hidden",
            LayerIndex = 1,
            Advertised = false,
        }),
    ];

    private static MetadataV2Layer[] BuildProtectedAndHiddenPublications() =>
    [
        BuildLayer(new LayerSpec
        {
            Id = "pub-org",
            Name = "staff_assets",
            DatasetId = "res-org",
            ServiceId = "svc-org",
            BindingId = "bind-org",
            LayerIndex = 0,
            IsPrimary = true,
            Advertised = true,
        }),
        BuildLayer(new LayerSpec
        {
            Id = "pub-restricted",
            Name = "classified_zones",
            DatasetId = "res-restricted",
            ServiceId = "svc-restricted",
            BindingId = "bind-restricted",
            LayerIndex = 0,
            IsPrimary = true,
            Advertised = true,
        }),
        BuildLayer(new LayerSpec
        {
            Id = "pub-hidden-only",
            Name = "hidden_only_layer",
            DatasetId = "res-hidden",
            ServiceId = "svc-hidden-only",
            BindingId = "bind-hidden",
            LayerIndex = 0,
            Advertised = false,
        }),
    ];

    private sealed record ResourceSpec
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Title { get; init; }
        public required string Publisher { get; init; }
        public required IReadOnlyList<string> Tags { get; init; }
        public required MetadataV2Bbox Bbox { get; init; }
        public MetadataV2TimeRange? Temporal { get; init; }
        public required AccessPolicy Policy { get; init; }
    }

    private sealed record LayerSpec
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public string? Publisher { get; init; }
        public required string DatasetId { get; init; }
        public required string ServiceId { get; init; }
        public required string BindingId { get; init; }
        public int LayerIndex { get; init; }
        public bool IsPrimary { get; init; }
        public bool Advertised { get; init; } = true;
        public IReadOnlyList<string> DisabledProtocols { get; init; } = [];
    }

    private static MetadataV2Object BuildResource(ResourceSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = spec.Id,
            Name = spec.Name,
            Title = spec.Title,
            Publisher = spec.Publisher,
            Tags = spec.Tags,
        },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            Bbox = spec.Bbox,
            SpatialReference = MetadataV2SpatialReference.Wgs84,
        },
        Temporal = spec.Temporal is null ? null : new MetadataV2ObjectTemporal { Extent = spec.Temporal },
        AccessPolicy = spec.Policy,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2Layer BuildLayer(LayerSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = spec.Id, Name = spec.Name, Publisher = spec.Publisher },
        ObjectId = spec.DatasetId,
        ServiceId = spec.ServiceId,
        StorageBindingId = spec.BindingId,
        LayerTypeValue = MetadataV2LayerType.OgcCollection,
        LayerIndex = spec.LayerIndex,
        ServiceLocalId = spec.Name,
        IsPrimary = spec.IsPrimary,
        Advertised = spec.Advertised,
        DisabledProtocols = spec.DisabledProtocols,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2StorageBinding Binding(string id, string datasetId, int storageLayerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ObjectId = datasetId,
        StorageType = MetadataV2StorageType.RelationalTable,
        StorageLayerId = storageLayerId,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private static MetadataV2TimeRange TimeRange(DateTimeOffset start, DateTimeOffset end)
        => new() { Start = start, End = end };
}
