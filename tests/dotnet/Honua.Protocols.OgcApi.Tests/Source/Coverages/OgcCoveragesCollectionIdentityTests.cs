// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesCollectionIdentityTests
{
    [IntegrationTheory]
    [InlineData(false, false, false, 1, false)]
    [InlineData(false, false, true, 1, false)]
    [InlineData(true, false, false, 2, false)]
    [InlineData(false, true, true, 1, false)]
    [InlineData(true, true, true, 1, false)]
    [InlineData(false, false, false, 1, true)]
    [InlineData(false, false, true, 1, true)]
    [InlineData(true, false, false, 2, true)]
    [InlineData(false, true, true, 1, true)]
    [InlineData(true, true, true, 1, true)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/coverages/collections")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    public async Task Collections_ResourceAliases_ReturnUniqueAccessibleCollectionIds(
        bool distinctStorage, bool privateAlias, bool primaryAlias, int expectedAnonymousCount, bool distinctPublicIds)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("base-resource", "Base coverage", MetadataV2ObjectType.RasterDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("base-storage", "base-resource", "honua.raster_data", storageLayerId: 2000)
            .AddService("base-service", "base_coverage", protocols: ["OGC-API-Coverages"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("alias-service", "alias_coverage", protocols: ["OGC-API-Coverages"],
                accessPolicy: new AccessPolicy { AllowAnonymous = distinctStorage || !privateAlias })
            .AddPublication("base-publication", "base-service", "base-resource",
                layerIndex: distinctPublicIds ? 5000 : 2000, storageBindingId: "base-storage");

        if (distinctStorage)
        {
            builder
                .AddResource("alias-resource", "Alias coverage", MetadataV2ObjectType.RasterDataset,
                    accessPolicy: new AccessPolicy { AllowAnonymous = !privateAlias })
                .AddStorageBinding("alias-storage", "alias-resource", "honua.raster_data", storageLayerId: 2001)
                .AddPublication("alias-publication", "alias-service", "alias-resource",
                    layerIndex: distinctPublicIds ? 6000 : 2001, storageBindingId: "alias-storage", isPrimary: primaryAlias);
        }
        else
        {
            builder.AddPublication("alias-publication", "alias-service", "base-resource",
                layerIndex: distinctPublicIds ? 6000 : 2000, storageBindingId: "base-storage", isPrimary: primaryAlias);
        }

        await using var fixture = CreateFixture(builder.BuildProvider());
        await fixture.InitializeAsync();
        using var anonymous = fixture.CreateClient();
        await AssertCollectionsAsync(anonymous, expectedAnonymousCount, "Base coverage");
        using var admin = fixture.CreateAdminClient();
        await AssertCollectionsAsync(admin, distinctStorage ? 2 : 1, "Base coverage");
    }

    [IntegrationTheory]
    [InlineData(MetadataV2ObjectType.FeatureDataset, true, false, "Second coverage")]
    [InlineData(MetadataV2ObjectType.RasterDataset, true, false, "First coverage")]
    [InlineData(MetadataV2ObjectType.RasterDataset, false, false, "First coverage")]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/coverages/collections")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    public async Task Collections_DistinctResourcesSharingStorageNumber_SelectOnlyIndexedDataset(
        MetadataV2ObjectType firstType, bool indexedPrivate, bool otherPrivate, string expectedAdminTitle)
    {
        var firstPrivate = firstType == MetadataV2ObjectType.RasterDataset ? indexedPrivate : otherPrivate;
        var secondPrivate = firstType == MetadataV2ObjectType.RasterDataset ? otherPrivate : indexedPrivate;
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("first-resource", "First coverage", firstType,
                accessPolicy: new AccessPolicy { AllowAnonymous = !firstPrivate })
            .AddResource("second-resource", "Second coverage", MetadataV2ObjectType.RasterDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = !secondPrivate })
            .AddStorageBinding("first-storage", "first-resource", "honua.raster_data", storageLayerId: 2000)
            .AddStorageBinding("second-storage", "second-resource", "honua.raster_data", storageLayerId: 2000)
            .AddService("first-service", "first_coverage", protocols: ["OGC-API-Coverages"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("second-service", "second_coverage", protocols: ["OGC-API-Coverages"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("first-publication", "first-service", "first-resource",
                layerIndex: 2000, storageBindingId: "first-storage")
            .AddPublication("second-publication", "second-service", "second-resource",
                layerIndex: 2000, storageBindingId: "second-storage", isPrimary: true)
            .BuildProvider();

        await using var fixture = CreateFixture(graph);
        await fixture.InitializeAsync();
        using var anonymous = fixture.CreateClient();
        if (indexedPrivate)
        {
            using var listResponse = await anonymous.GetAsync("/ogc/coverages/collections");
            var listBody = await listResponse.Content.ReadAsStringAsync();
            listResponse.StatusCode.Should().Be(HttpStatusCode.OK, listBody);
            using var listDocument = JsonDocument.Parse(listBody);
            listDocument.RootElement.GetProperty("collections").EnumerateArray().Should().BeEmpty();

            using var detailResponse = await anonymous.GetAsync("/ogc/coverages/collections/2000");
            detailResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        else
        {
            await AssertCollectionsAsync(anonymous, 1, expectedAdminTitle);
        }

        using var admin = fixture.CreateAdminClient();
        await AssertCollectionsAsync(admin, 1, expectedAdminTitle);
    }

    private static WebAppFixture CreateFixture(IMetadataV2GraphProvider graph)
    {
        var store = Substitute.For<IRasterStore>();
        store.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = call.ArgAt<int>(0),
                LayerId = call.ArgAt<int>(0),
                Name = "gradient",
                Width = 4,
                Height = 4,
                BandCount = 2,
                PixelType = "32BF",
                Srid = 4326,
                GeoTransform = [-122.44, 0.01, 0, 37.78, 0, -0.01],
                Extent = new RasterExtent { XMin = -122.44, YMin = 37.74, XMax = -122.40, YMax = 37.78, Srid = 4326 },
                CreatedAt = DateTimeOffset.UnixEpoch
            }));
        return new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        }).ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphProvider>();
            services.AddSingleton<IMetadataV2GraphProvider>(graph);
            services.RemoveAll<IRasterStore>();
            services.AddSingleton(store);
        });
    }

    private static async Task AssertCollectionsAsync(HttpClient client, int expectedCount, string expectedPrimaryTitle)
    {
        using var response = await client.GetAsync("/ogc/coverages/collections");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var collections = document.RootElement.GetProperty("collections").EnumerateArray().ToArray();
        var ids = collections.Select(collection => collection.GetProperty("id").GetString()).ToArray();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().HaveCount(expectedCount);
        ids.Should().Contain("2000");
        collections.Single(collection => collection.GetProperty("id").GetString() == "2000")
            .GetProperty("title").GetString().Should().Be(expectedPrimaryTitle);
        foreach (var collection in collections)
        {
            var self = collection.GetProperty("links").EnumerateArray()
                .Single(link => link.GetProperty("rel").GetString() == "self")
                .GetProperty("href").GetString();
            using var detailResponse = await client.GetAsync(self);
            var detailBody = await detailResponse.Content.ReadAsStringAsync();
            detailResponse.StatusCode.Should().Be(HttpStatusCode.OK, detailBody);
            using var detail = JsonDocument.Parse(detailBody);
            detail.RootElement.GetProperty("id").GetString().Should().Be(collection.GetProperty("id").GetString());
            detail.RootElement.GetProperty("title").GetString().Should().Be(collection.GetProperty("title").GetString());
        }
    }
}
