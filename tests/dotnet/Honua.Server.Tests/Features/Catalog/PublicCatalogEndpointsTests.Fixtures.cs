// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Catalog;

internal static class PublicCatalogEndpointTestHelpers
{
    internal const string EntitledRole = "catalog-restricted-reader";
    internal const string Referer = "https://public-catalog-proof.example/";

    internal static WebAppFixture CreateFixture()
        => new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    internal static void ConfigureAccessIsolationGraph(WebAppFixture fixture)
    {
        fixture.MutateV2Graph(graph =>
        {
            var baseResource = graph.Resources[0];
            var baseBinding = graph.StorageBindings.First(b => b.ObjectId == baseResource.Metadata.Id);

            return graph with
            {
                Folders = BuildFolders(),
                Resources = BuildResources(baseResource),
                StorageBindings = BuildBindings(baseBinding),
                Services = BuildServices(),
                Publications = BuildPublications(),
            };
        });
    }

    internal static string[] ReadItemIds(JsonElement data)
        => data.GetProperty("items").EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString()!)
            .ToArray();

    internal static string[] ReadFacetValues(JsonElement data, string facetName)
        => data.GetProperty("facets").GetProperty(facetName).EnumerateArray()
            .Select(static bucket => bucket.GetProperty("value").GetString()!)
            .ToArray();

    internal static async Task<string> IssueTokenAsync(WebAppFixture fixture, string userId, string role)
        => (await fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                userId,
                userId,
                TenantId: null,
                Roles: [role],
                PortalTokenClientType.Referer,
                Referer,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None)).Token;

    internal static async Task<HttpResponseMessage> SendGetAsync(WebAppFixture fixture, string? token, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Referrer = new Uri(Referer);
        }

        using var client = fixture.CreateClient();
        return await client.SendAsync(request);
    }

    private static MetadataV2Folder[] BuildFolders() =>
    [
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "folder-public",
                Name = "PublicFolder",
                Title = "Public Folder",
                Publisher = "Public GIS",
            },
        },
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "folder-secret",
                Name = "SecretFolder",
                Title = "Secret Operations",
                Publisher = "Secret Team",
            },
        },
    ];

    private static MetadataV2Object[] BuildResources(MetadataV2Object baseResource) =>
    [
        BuildPublicResource(baseResource),
        baseResource with
        {
            Metadata = baseResource.Metadata with
            {
                Id = "res-org",
                Name = "org_parcels",
                Title = "Org Parcels",
                Publisher = "Org GIS",
                Tags = ["org-tag"],
            },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [] },
        },
        baseResource with
        {
            Metadata = baseResource.Metadata with
            {
                Id = "res-secret",
                Name = "secret_ops",
                Title = "Classified Ops",
                Publisher = "Secret Team",
                Tags = ["secret-only-tag"],
            },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] },
        },
    ];

    private static MetadataV2Object BuildPublicResource(MetadataV2Object baseResource) => baseResource with
    {
        Metadata = baseResource.Metadata with
        {
            Id = "res-public",
            Name = "public_parcels",
            Title = "Public Parcels",
            Publisher = "Public GIS",
            Tags = ["civic"],
        },
        Spatial = (baseResource.Spatial ?? new MetadataV2ObjectSpatial()) with
        {
            Bbox = new MetadataV2Bbox { West = -122.5, South = 37.7, East = -122.3, North = 37.85 },
        },
        Temporal = new MetadataV2ObjectTemporal
        {
            Extent = new MetadataV2TimeRange
            {
                Start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero),
            },
        },
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
    };

    private static MetadataV2StorageBinding[] BuildBindings(MetadataV2StorageBinding baseBinding) =>
    [
        baseBinding with { Metadata = baseBinding.Metadata with { Id = "bind-public" }, ObjectId = "res-public" },
        baseBinding with { Metadata = baseBinding.Metadata with { Id = "bind-org" }, ObjectId = "res-org" },
        baseBinding with { Metadata = baseBinding.Metadata with { Id = "bind-secret" }, ObjectId = "res-secret" },
    ];

    private static MetadataV2Service[] BuildServices() =>
    [
        BuildPublicService(),
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "svc-org",
                Name = "org_parcels_svc",
                Title = "Org Parcels Service",
                Publisher = "Org GIS",
            },
            FolderId = "folder-public",
            PublicName = "OrgParcels",
            ServiceType = MetadataV2ServiceType.OgcApiFeatures,
            Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures],
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [] },
            LayerIds = ["pub-org"],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        },
        new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "svc-secret",
                Name = "secret_ops_svc",
                Title = "Secret Operations",
                Publisher = "Secret Team",
                Tags = ["secret-only-tag"],
            },
            FolderId = "folder-secret",
            PublicName = "SecretOps",
            ServiceType = MetadataV2ServiceType.OgcApiFeatures,
            Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.Wms],
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = [EntitledRole] },
            LayerIds = ["pub-secret"],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        },
    ];

    private static MetadataV2Service BuildPublicService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "svc-public",
            Name = "public_parcels_svc",
            Title = "Public Parcels Service",
            Publisher = "Public GIS",
            Tags = ["civic"],
        },
        FolderId = "folder-public",
        PublicName = "PublicParcels",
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
        LayerIds = ["pub-public"],
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };

    private sealed record PublicationSpec
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Publisher { get; init; }
        public required string DatasetId { get; init; }
        public required string ServiceId { get; init; }
        public required string BindingId { get; init; }
        public IReadOnlyList<string> DisabledProtocols { get; init; } = [];
    }

    private static MetadataV2Layer[] BuildPublications() =>
    [
        BuildPublication(new PublicationSpec
        {
            Id = "pub-public",
            Name = "public_parcels",
            Publisher = "Public GIS",
            DatasetId = "res-public",
            ServiceId = "svc-public",
            BindingId = "bind-public",
            DisabledProtocols = [ServiceProtocols.Wfs20],
        }),
        BuildPublication(new PublicationSpec
        {
            Id = "pub-org",
            Name = "org_parcels",
            Publisher = "Org GIS",
            DatasetId = "res-org",
            ServiceId = "svc-org",
            BindingId = "bind-org",
        }),
        BuildPublication(new PublicationSpec
        {
            Id = "pub-secret",
            Name = "secret_ops",
            Publisher = "Secret Team",
            DatasetId = "res-secret",
            ServiceId = "svc-secret",
            BindingId = "bind-secret",
        }),
    ];

    private static MetadataV2Layer BuildPublication(PublicationSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = spec.Id, Name = spec.Name, Publisher = spec.Publisher },
        ObjectId = spec.DatasetId,
        ServiceId = spec.ServiceId,
        StorageBindingId = spec.BindingId,
        LayerTypeValue = MetadataV2LayerType.OgcCollection,
        LayerIndex = 0,
        ServiceLocalId = spec.Name,
        IsPrimary = true,
        Advertised = true,
        DisabledProtocols = spec.DisabledProtocols,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
    };
}
