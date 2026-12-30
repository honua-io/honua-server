// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;

[Collection("Database.OgcApiData")]
[Protocol(TestProtocols.OgcApiCoverages)]
public sealed class OgcCoveragesSharedCacheTests
{
    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/coverages")]
    [Endpoint("GET /ogc/coverages/conformance")]
    [Endpoint("GET /ogc/coverages/api")]
    [Endpoint("GET /ogc/coverages/openapi.json")]
    [Endpoint("GET /ogc/coverages/collections")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/schema")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_CacheHeaders_SharePublicMetadataAndExcludeCoverageData()
    {
        var exportQueries = new List<RasterQuery>();
        var raster = CoverageDepthRasterStore.CreateRasterInfo(903, width: 64, height: 64, pixelSize: 0.003125);
        var rasterStore = CoverageDepthRasterStore.Create(raster, exportQueries, emptyDataForSingleBand: null);

        await using var fixture = CreateFixture().ReplaceService(rasterStore);
        await fixture.InitializeAsync();

        // Anonymous public metadata and discovery routes declare MetadataDocument shared caching.
        using var anonymousClient = fixture.CreateClient();
        await AssertPublicMetadataSharedCacheAsync(anonymousClient);
        await AssertCoverageNotSharedCachedAsync(anonymousClient);

        // Credentialed requests must never leave as shared-cacheable even on metadata routes.
        // Use CreateAdminClient() explicitly because custom ConfigureWebHost fixtures do not
        // attach X-API-Key to fixture.Client.
        using var credentialedClient = fixture.CreateAdminClient();
        await AssertCredentialedMetadataPrivateAsync(credentialedClient);

        // Restricted collections must stay private, no-store for anonymous callers too.
        // Coverages serves the raster dataset (res-image-test), not the co-numbered feature dataset.
        var restricted = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["catalog-reader"] };
        fixture.MutateV2Graph(graph => graph with
        {
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id == "res-image-test"
                    ? resource with { AccessPolicy = restricted }
                    : resource),
            ],
        });
        await AssertRestrictedMetadataPrivateAsync(anonymousClient);
    }

    private static async Task AssertPublicMetadataSharedCacheAsync(HttpClient anonymousClient)
    {
        foreach (var path in new[]
        {
            "/ogc/coverages",
            "/ogc/coverages/conformance",
            "/ogc/coverages/api",
            "/ogc/coverages/openapi.json",
            "/ogc/coverages/collections",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/schema",
        })
        {
            using var response = await anonymousClient.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            var cacheControl = response.Headers.CacheControl;
            cacheControl.Should().NotBeNull(path);
            cacheControl!.Public.Should().BeTrue("{0} is public metadata and should be shared-cacheable", path);
            cacheControl.SharedMaxAge.Should().BeGreaterThan(TimeSpan.Zero, "{0} should advertise s-maxage", path);
        }
    }

    private static async Task AssertCoverageNotSharedCachedAsync(HttpClient anonymousClient)
    {
        using var coverage = await anonymousClient.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?bbox=-122.45,37.75,-122.35,37.85");
        coverage.StatusCode.Should().Be(HttpStatusCode.OK);
        coverage.Headers.CacheControl?.Private.Should().BeTrue("/coverage must not be shared-cached");
        coverage.Headers.CacheControl?.NoStore.Should().BeTrue("/coverage must not be stored");
    }

    private static async Task AssertCredentialedMetadataPrivateAsync(HttpClient credentialedClient)
    {
        foreach (var path in new[]
        {
            "/ogc/coverages",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/schema",
        })
        {
            using var credentialed = await credentialedClient.GetAsync(path);
            credentialed.StatusCode.Should().Be(HttpStatusCode.OK, path);
            credentialed.Headers.CacheControl?.Private.Should().BeTrue("credentialed {0} must stay private", path);
            credentialed.Headers.CacheControl?.NoStore.Should().BeTrue("credentialed {0} must not be stored", path);
        }
    }

    private static async Task AssertRestrictedMetadataPrivateAsync(HttpClient anonymousClient)
    {
        foreach (var path in new[]
        {
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/schema",
        })
        {
            using var denied = await anonymousClient.GetAsync(path);
            denied.StatusCode.Should().NotBe(HttpStatusCode.OK, path);
            denied.Headers.CacheControl?.Private.Should().BeTrue("refused {0} must stay private", path);
            denied.Headers.CacheControl?.NoStore.Should().BeTrue("refused {0} must not be stored", path);
        }
    }

    private static WebAppFixture CreateFixture()
        => new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
}
