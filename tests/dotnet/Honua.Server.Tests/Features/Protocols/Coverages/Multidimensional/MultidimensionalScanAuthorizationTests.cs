// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

[Protocol(TestProtocols.OgcApiCoverages)]
[Operation(Operations.Query)]
public sealed class MultidimensionalScanAuthorizationTests
{
    private const int TargetLayerId = 7;

    [UnitTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    public async Task PublicScanRoute_AnonymousOnPrivateLayer_Returns401BeforeStoreRead()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        var authorizer = CreateAuthorizer(new AccessDecision(false, true));
        await using var app = await StartHostAsync(store, authorizer, user: null);

        using var response = await app.GetTestClient().GetAsync($"/api/v1/datacubes/{TargetLayerId}/scan");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain(AuthenticationChallenge.ApiKeyChallenge);
        await store.DidNotReceive().ListByLayerAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    public async Task PublicScanRoute_ForbiddenCallerOrCrossTenant_Returns403BeforeStoreRead()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        var authorizer = CreateAuthorizer(AccessDecision.Forbidden());
        var nonAdminUser = CreateNonAdminPrincipal("tenant-b-reader");
        await using var app = await StartHostAsync(store, authorizer, nonAdminUser);

        using var response = await app.GetTestClient().GetAsync($"/api/v1/datacubes/{TargetLayerId}/scan");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await store.DidNotReceive().ListByLayerAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    public async Task PublicScanRoute_ReadAuthorizedNonAdminUser_Returns200WithoutStorageLocations()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        store.ListByLayerAsync(TargetLayerId, Arg.Any<CancellationToken>()).Returns([CreateScannedRegistration()]);
        var authorizer = CreateAuthorizer(AccessDecision.Allowed());
        var nonAdminUser = CreateNonAdminPrincipal("viewer-user");
        await using var app = await StartHostAsync(store, authorizer, nonAdminUser);

        using var response = await app.GetTestClient().GetAsync($"/api/v1/datacubes/{TargetLayerId}/scan");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl?.Private.Should().BeTrue();
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        body.Should().NotContain("private-bucket").And.NotContain("secret/data.nc").And.NotContain("AwsS3");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("schema").GetString().Should().Be("honua.multidim-scan/v1");
        doc.RootElement.GetProperty("coverageId").GetInt64().Should().Be(55);
    }

    [UnitTest]
    public async Task PublicScanRoute_UnscannedCoverage_Returns409WithStableProblemCode()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        var unscanned = CreateScannedRegistration() with { Metadata = null, MetadataScannedAt = null };
        store.ListByLayerAsync(TargetLayerId, Arg.Any<CancellationToken>()).Returns([unscanned]);
        await using var app = await StartHostAsync(store, CreateAuthorizer(AccessDecision.Allowed()), CreateNonAdminPrincipal("reader"));

        using var response = await app.GetTestClient().GetAsync($"/api/v1/datacubes/{TargetLayerId}/scan");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("code").GetString().Should().Be(MultidimensionalCoverageProblemCodes.NotScanned);
    }

    [UnitTest]
    public async Task PublicScanRoute_NoCoverageRegistered_Returns404WithStableProblemCode()
    {
        var store = Substitute.For<IMultidimensionalCoverageStore>();
        store.ListByLayerAsync(TargetLayerId, Arg.Any<CancellationToken>()).Returns([]);
        await using var app = await StartHostAsync(store, CreateAuthorizer(AccessDecision.Allowed()), CreateNonAdminPrincipal("reader"));

        using var response = await app.GetTestClient().GetAsync($"/api/v1/datacubes/{TargetLayerId}/scan");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("code").GetString().Should().Be(MultidimensionalCoverageProblemCodes.CoverageNotFound);
    }

    private static async Task<WebApplication> StartHostAsync(
        IMultidimensionalCoverageStore store,
        ILayerAccessAuthorizer authorizer,
        ClaimsPrincipal? user)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddApiVersioning();
        builder.Services.AddOutputCache();
        builder.Services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(CreateGraph()));
        builder.Services.AddSingleton(authorizer);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IZarrStore>(new InMemoryZarrStore());

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            if (user is not null)
            {
                ctx.User = user;
            }

            await next();
        });
        app.MapMultidimensionalCoverageEndpoints(Honua.Core.Configuration.ServerSurfacePlaneSelection.Public);
        await app.StartAsync();
        return app;
    }

    private static ClaimsPrincipal CreateNonAdminPrincipal(string name)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, "Viewer")], "Bearer"));

    private static ILayerAccessAuthorizer CreateAuthorizer(AccessDecision decision)
    {
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<MetadataV2Layer>(), Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(), AuthorizationOperation.Query, Arg.Any<CancellationToken>())
            .Returns(decision);
        return authorizer;
    }

    private static MetadataV2Graph CreateGraph()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "sst", MetadataV2ObjectType.RasterDataset)
            .AddService("svc-1", "climate")
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: TargetLayerId)
            .Build();

    private static MultidimensionalCoverageRegistration CreateScannedRegistration() => new()
    {
        Id = 55,
        LayerId = TargetLayerId,
        Name = "private-sst",
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "private-bucket",
        ObjectKey = "secret/data.nc",
        Variables = ["sst"],
        Metadata = new MultidimensionalCoverageMetadata
        {
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Srid = 4326,
            Variables = [new MultidimensionalCoverageVariable("sst", "Float32", [new("time", 2)], null, "degC", null, null, null)],
            Conventions = new MultidimensionalCoverageConventions { RawConventions = "CF-1.8", CfVersion = "1.8" },
        },
        MetadataScannedAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
