// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Scene.GeoVolumes;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Protocols.Scene.UnitTests.Source;

[Protocol(TestProtocols.OgcApiGeoVolumes)]
public sealed class GeoVolumesHandlerTests
{
    private const string BaseUrl = "https://example.test";

    private readonly ISceneRegistrationService _registration = Substitute.For<ISceneRegistrationService>();
    private readonly ISceneDatasetRegistry _registry = Substitute.For<ISceneDatasetRegistry>();

    [UnitTest]
    public async Task ListCollections_RegisteredScene_NeverOpensSceneAssets()
    {
        _registration.ListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([BuildScene()]);

        var (status, body) = await ListAsync(BuildServices("serve.3d-tiles-scene"));

        status.Should().Be(StatusCodes.Status200OK);
        body.Should().Contain("\"numberMatched\":1");
        await _registry.DidNotReceiveWithAnyArgs().FindAsync(default!, default);
    }

    [UnitTest]
    public async Task ListCollections_CatalogFailure_ReturnsServerErrorWithoutExceptionText()
    {
        _registration.ListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("secret-host refused"));

        var (status, body) = await ListAsync(BuildServices("serve.3d-tiles-scene"));

        status.Should().Be(StatusCodes.Status500InternalServerError);
        body.Should().NotContain("secret-host");
    }

    [UnitTest]
    public async Task ListCollections_Cancelled_PropagatesCancellation()
    {
        _registration.ListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        var act = () => ListAsync(BuildServices("serve.3d-tiles-scene"));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public void TryProject_ThreeDTilesSwitchOff_IsNotAGeoVolume()
    {
        var projection = new GeoVolumeCollectionProjection(BuildServices(), BaseUrl);

        projection.ServesThreeDTiles.Should().BeFalse();
        projection.ServesI3s.Should().BeFalse();
        projection.TryProject(new(BuildScene(), Scene: null)).Should().BeNull();
    }

    [UnitTest]
    public void TryProject_ConfigurationOnlyScene_IsNotAGeoVolume()
    {
        var scene = new SceneDataset { Id = "configured", Name = "Configured", AssetRoot = "/scenes/configured" };
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        projection.TryProject(new(Record: null, scene)).Should().BeNull();
    }

    [UnitTest]
    public void TryProject_TerrainScene_IsNotAGeoVolume()
    {
        var terrain = BuildScene() with { DatasetType = SceneDatasetType.Terrain };
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        projection.TryProject(new(terrain, Scene: null)).Should().BeNull();
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(1.0, null)]
    [InlineData(null, 1.0)]
    public void TryProject_OneUnknownHeight_IsNotAGeoVolume(double? zMin, double? zMax)
    {
        var scene = BuildScene() with { Extent = new SceneExtent(10, 50, 11, 51, zMin, zMax) };
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        projection.TryProject(new(scene, Scene: null)).Should().BeNull();
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(10, 55, 11, 50, 0, 10)]
    [InlineData(10, 50, 11, 51, 90, 10)]
    [InlineData(-181, 50, 11, 51, 0, 10)]
    [InlineData(10, -91, 11, 51, 0, 10)]
    [InlineData(double.NaN, 50, 11, 51, 0, 10)]
    [InlineData(10, 50, 11, 51, 0, double.PositiveInfinity)]
    public void TryProject_MalformedExtent_IsOmitted(
        double xMin, double yMin, double xMax, double yMax, double zMin, double zMax)
    {
        var scene = BuildScene() with { Extent = new SceneExtent(xMin, yMin, xMax, yMax, zMin, zMax) };
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        projection.TryProject(new(scene, Scene: null)).Should().BeNull();
    }

    [UnitTest]
    public void TryProject_AntimeridianCrossingExtent_IsPreserved()
    {
        var scene = BuildScene() with { Extent = new SceneExtent(179, -10, -179, 10, 0, 50) };
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        var collection = projection.TryProject(new(scene, Scene: null));

        collection.Should().NotBeNull();
        collection!.Extent.Spatial!.BoundingBox[0].Should().Equal(179, -10, 0, -179, 10, 50);
    }

    [UnitTest]
    public void TryProject_HostedScene_LinksToTheExistingTilesetRoute()
    {
        var projection = new GeoVolumeCollectionProjection(BuildServices("serve.3d-tiles-scene"), BaseUrl);

        var collection = projection.TryProject(new(BuildScene(), Scene: null));

        collection!.Links.Should().BeEquivalentTo(
        [
            Link.Create($"{BaseUrl}/ogc/geovolumes/collections/tower", "self", "application/json", "Tower"),
            Link.Create(
                $"{BaseUrl}/scenes/tower/tileset.json",
                "https://www.opengis.net/def/rel/ogc/1.0/3d-geovolumes",
                "application/json",
                "Tower: 3D Tiles"),
        ]);
    }

    private static async Task<(int Status, string Body)> ListAsync(IServiceProvider services)
    {
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = body } };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");

        var result = await GeoVolumesHandler.ListCollectionsAsync(context, default, NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);

        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private ServiceProvider BuildServices(params string[] enabledCapabilities)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(enabledCapabilities.ToDictionary(
                capability => $"Capabilities:Experimental:{capability}:Enabled", string? (_) => "true"))
            .Build();

        return new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(_registration)
            .AddSingleton(_registry)
            .BuildServiceProvider();
    }

    private static SceneDatasetRecord BuildScene() => new()
    {
        Id = "tower",
        Name = "Tower",
        AssetRoot = "/scenes/tower",
        Extent = new SceneExtent(10, 50, 11, 51, ZMin: 5, ZMax: 95.5),
        CreatedBy = "test",
    };
}
