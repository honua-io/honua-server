// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Tiles;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection(MapServerTileGenerationCacheTestGroup.Name)]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerImageContractTests
{
    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_GenerationChange_ChangesKey()
    {
        var unchanged = BuildKey(generation: 0);
        var edited = BuildKey(generation: 2);

        edited.Should().NotBe(unchanged);
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_PaintOrderChange_ChangesKey()
    {
        var road = RasterMapRenderingPipeline.CreateRenderLayerDescriptorFromV2(20, true, MetadataV2GeometryType.LineString);
        var parcels = RasterMapRenderingPipeline.CreateRenderLayerDescriptorFromV2(10, true, MetadataV2GeometryType.Polygon);

        var roadOnTop = BuildKey(generation: 0, [parcels, road]);
        var parcelsOnTop = BuildKey(generation: 0, [road, parcels]);

        roadOnTop.Should().NotBe(parcelsOnTop, "a tile painted in another layer order is a different image");
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveTileCacheGeneration_DisabledCache_DoesNotQueryTheChangeLog()
    {
        MapServerEndpoints.ResetTileGenerationCacheForTests();
        var tracker = Tracker(9);
        var clock = new ManualTimeProvider();

        var withoutStore = CreateGenerationRequest(tracker, clock) with { Storage = null };
        var withCacheDisabled = CreateGenerationRequest(tracker, clock) with { StorageOptions = new CloudStorageOptions { Enabled = false } };

        var missingStore = await CloudTileGenerationCache.ResolveAsync(withoutStore, CancellationToken.None);
        var disabled = await CloudTileGenerationCache.ResolveAsync(withCacheDisabled, CancellationToken.None);

        missingStore.Should().Be(0);
        disabled.Should().Be(0);
        await tracker.DidNotReceive().GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveTileCacheGeneration_ReusesAFreshObservationAndSurvivesADatabaseOutage()
    {
        MapServerEndpoints.ResetTileGenerationCacheForTests();
        var clock = new ManualTimeProvider();
        var observed = Tracker(4);
        var newer = Tracker(11);
        var down = TrackerThrowing(new IOException("database unavailable"));

        var first = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(observed, clock), CancellationToken.None);
        var duringFreshness = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(newer, clock), CancellationToken.None);

        clock.Now = clock.Now.AddSeconds(3);
        var afterOutage = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(down, clock), CancellationToken.None);
        var stillHeld = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(newer, clock), CancellationToken.None);

        first.Should().Be(4);
        duringFreshness.Should().Be(4);
        afterOutage.Should().Be(4);
        stillHeld.Should().Be(4);
        await observed.Received(1).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
        await newer.DidNotReceive().GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
        await down.Received(1).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveTileCacheGeneration_ColdDatabaseOutage_KeepsTheStableKeyWithoutRetrying()
    {
        MapServerEndpoints.ResetTileGenerationCacheForTests();
        var clock = new ManualTimeProvider();
        var down = TrackerThrowing(new IOException("database unavailable"));
        var recovered = Tracker(8);

        var first = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(down, clock), CancellationToken.None);
        var held = await CloudTileGenerationCache.ResolveAsync(
            CreateGenerationRequest(recovered, clock), CancellationToken.None);

        first.Should().Be(0);
        held.Should().Be(0);
        await down.Received(1).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
        await recovered.DidNotReceive().GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public void TryResolveMapServerRequestSrid_OmittedSr_UsesAdvertisedWebMercator()
    {
        var resolved = MapServerEndpoints.TryResolveMapServerRequestSrid(
            srValue: null,
            geometryLatestWkid: null,
            geometryWkid: null,
            serviceSrid: 4326,
            out var srid,
            out var error);

        resolved.Should().BeTrue();
        error.Should().BeNull();
        srid.Should().Be(3857);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public void TryResolveMapServerRequestSrid_ExplicitSr_WinsOverGeometryAndService()
    {
        var resolved = MapServerEndpoints.TryResolveMapServerRequestSrid(
            "4326",
            geometryLatestWkid: 3857,
            geometryWkid: 4269,
            serviceSrid: 3857,
            out var srid,
            out var error);

        resolved.Should().BeTrue();
        error.Should().BeNull();
        srid.Should().Be(4326);
    }

    [UnitTest]
    [Operation(Operations.Find)]
    public void TryResolveMapServerRequestSrid_GeometryWkid_UsedWhenSrOmitted()
    {
        MapServerEndpoints.TryResolveMapServerRequestSrid(
            srValue: null,
            geometryLatestWkid: 32610,
            geometryWkid: 4269,
            serviceSrid: 4326,
            out var latest,
            out _).Should().BeTrue();
        latest.Should().Be(32610);

        MapServerEndpoints.TryResolveMapServerRequestSrid(
            srValue: "  ",
            geometryLatestWkid: null,
            geometryWkid: 4269,
            serviceSrid: 4326,
            out var wkid,
            out _).Should().BeTrue();
        wkid.Should().Be(4269);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public void TryResolveMapServerRequestSrid_InvalidSr_FailsAndAssignsServiceSrid()
    {
        var resolved = MapServerEndpoints.TryResolveMapServerRequestSrid(
            "not-a-sr",
            geometryLatestWkid: 3857,
            geometryWkid: 4326,
            serviceSrid: 4269,
            out var srid,
            out var error);

        resolved.Should().BeFalse();
        error.Should().Be("Invalid sr parameter.");
        srid.Should().Be(4269);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void TryParseBbox_OverLimit_RejectsBeforeSplitting()
    {
        var oversized = new string(',', RasterParsingHelpers.MaxBboxLength + 1);
        MapServerEndpoints.TryParseBbox(oversized, true, out _).Should().BeFalse();

        var accepted = false;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 16; i++)
        {
            accepted |= MapServerEndpoints.TryParseBbox(oversized, true, out _);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        accepted.Should().BeFalse();
        allocated.Should().BeLessThan(1024L, "the length limit should apply before allocating an array of tokens");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void TryParseBbox_PaddedView_UsesOneParseBudget()
    {
        const string padded = "-181,-91,181,91";
        RasterParsingHelpers.TryParseBoundingBox(padded, out _, out _, out _, out _).Should().BeTrue();
        MapServerEndpoints.TryParseBbox(padded, true, out _).Should().BeTrue();

        var valid = true;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            valid &= RasterParsingHelpers.TryParseBoundingBox(padded, out _, out _, out _, out _);
        }

        var between = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
        {
            valid &= MapServerEndpoints.TryParseBbox(padded, true, out _);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - between;
        valid.Should().BeTrue();
        allocated.Should().BeLessThan(between - before + 1024L, "axis fallback should reuse parsed ordinates");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void TryParseBbox_Geographic_PrefersInRangeAxesBeforeAllowingPadding()
    {
        MapServerEndpoints.TryParseBbox("-90,-180,90,180", true, out var swapped).Should().BeTrue();
        swapped.Should().Be(new SkiaMapRenderer.RenderExtent(-180, -90, 180, 90));
        MapServerEndpoints.TryParseBbox("-181,91,181,-91", true, out var padded).Should().BeTrue();
        padded.Should().Be(new SkiaMapRenderer.RenderExtent(-181, -91, 181, 91));
        MapServerEndpoints.TryParseBbox("-90,-180,90,180", false, out var projected).Should().BeTrue();
        projected.Should().Be(new SkiaMapRenderer.RenderExtent(-90, -180, 90, 180));
        MapServerEndpoints.TryParseBbox("1,2,3,4,5,6", true, out _).Should().BeFalse();
        MapServerEndpoints.TryParseBbox("1,NaN,3,4", true, out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public void DescribeTransferLimit_NamesRequestedCountAndRefusesPackage()
    {
        var message = TileExportGridPlanner.DescribeTransferLimit(1200, 64);

        message.Should().Contain("1200");
        message.Should().Contain("64");
        message.Should().Contain("estimateExportTilesSize");
        message.Should().Contain("The package was not created.");
    }

    [UnitTest]
    [Operation(Operations.Find)]
    public async Task HandleFind_InvalidLayerDefs_ReturnsBadRequestAndValidFindOrdersByOid()
    {
        var reader = Substitute.For<IFeatureReader>();
        var capturedQueries = new List<FeatureQuery>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedQueries.Add(call.ArgAt<FeatureQuery>(1));
                return QueryResult<Feature>.Create(0, []);
            });

        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-find", Name = "parcels" },
                    Protocols = ["MapServer"],
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    AccessPolicy = new AccessPolicy { AllowAnonymous = true }
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-0", Name = "Parcels" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                    SchemaFields =
                    [
                        new MetadataV2Field
                        {
                            Name = "parcel_id",
                            Type = MetadataV2FieldType.BigInteger,
                            Nullable = false,
                            SemanticRoles = ["id.primary"]
                        },
                        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
                    ],
                    Spatial = new MetadataV2ObjectSpatial
                    {
                        SpatialReference = MetadataV2SpatialReference.Wgs84,
                        GeometryType = MetadataV2GeometryType.Point
                    }
                }
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-0", Name = "Parcels" },
                    ServiceId = "svc-find",
                    ResourceId = "res-0",
                    LayerIndex = 0,
                    PublicationType = MetadataV2LayerType.EsriMapLayer
                }
            ]
        };

        var filterService = Substitute.For<IFilterExpressionService>();
        filterService.Parse(FilterLanguage.GeoServicesSql, Arg.Any<string>())
            .Returns(call =>
            {
                var sql = call.ArgAt<string>(1);
                return sql.Contains("NONEXISTENT_FIELD", StringComparison.Ordinal)
                    ? FilterParseResult.Failure("Field 'NONEXISTENT_FIELD' does not exist.")
                    : FilterParseResult.Success(
                        new BinaryExpression(
                            new Literal(1, LiteralType.Number),
                            BinaryOperator.Equal,
                            new Literal(1, LiteralType.Number)));
            });
        filterService.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(
                null,
                new SqlFragment("1=1", Array.Empty<object?>())));

        using var services = new ServiceCollection()
            .AddLogging()
            .AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .AddSingleton(filterService)
            .AddSingleton(reader)
            .AddSingleton(Substitute.For<IGeometryConverter>())
            .AddSingleton(Options.Create(new LimitsOptions()))
            .BuildServiceProvider();

        var handleFind = typeof(MapServerEndpoints).GetMethod(
            "HandleFind",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        // 1. Invalid layerDefs returns 400 error envelope instead of silently skipping the layer.
        var badContext = new DefaultHttpContext
        {
            RequestServices = services
        };
        badContext.Request.Method = "GET";
        badContext.Request.Path = "/rest/services/parcels/MapServer/find";
        badContext.Request.RouteValues["serviceId"] = "parcels";
        badContext.Request.QueryString = new QueryString(
            "?searchText=Test&layers=0&layerDefs=0:NONEXISTENT_FIELD=1&f=json");
        badContext.Response.Body = new MemoryStream();

        var badResult = await (Task<IResult>)handleFind.Invoke(null, [badContext])!;
        await badResult.ExecuteAsync(badContext);
        badContext.Response.Body.Position = 0;
        using var badReader = new StreamReader(badContext.Response.Body, leaveOpen: true);
        var badBody = await badReader.ReadToEndAsync();
        badBody.Should().Contain("400");
        badBody.Should().Contain("NONEXISTENT_FIELD");

        // 2. Valid find orders deterministically by the resolved OID field ("parcel_id").
        var okContext = new DefaultHttpContext
        {
            RequestServices = services
        };
        okContext.Request.Method = "GET";
        okContext.Request.Path = "/rest/services/parcels/MapServer/find";
        okContext.Request.RouteValues["serviceId"] = "parcels";
        okContext.Request.QueryString = new QueryString(
            "?searchText=Test&layers=0&f=json");
        okContext.Response.Body = new MemoryStream();

        var okResult = await (Task<IResult>)handleFind.Invoke(null, [okContext])!;
        await okResult.ExecuteAsync(okContext);
        capturedQueries.Should().ContainSingle();
        capturedQueries[0].OrderBy.Should().NotBeNull();
        capturedQueries[0].OrderBy!.Value.Should().ContainSingle()
            .Which.Field.Should().Be("parcel_id");
    }

    private static TileGenerationRequest CreateGenerationRequest(IChangeTracker tracker, TimeProvider clock)
        => new(Substitute.For<ICloudFileStorage>(), new CloudStorageOptions { Enabled = true }, tracker)
        {
            TimeProvider = clock,
            Logger = NullLogger.Instance
        };

    private static IChangeTracker Tracker(long generation)
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(generation);
        return tracker;
    }

    private static IChangeTracker TrackerThrowing(Exception exception)
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(exception));
        return tracker;
    }

    private static string BuildKey(
        long generation,
        IReadOnlyList<RasterMapRenderingPipeline.RenderLayerDescriptor>? renderLayers = null)
    {
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Revision = 1, Environment = "test" },
            "etag-stable",
            DateTimeOffset.UnixEpoch);
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "Parcels" }
        };

        return MapServerEndpoints.BuildMapServerTileCacheKey(
            generation,
            storageOptions: null,
            snapshot,
            serviceId: "parcels",
            service,
            renderLayers ?? [],
            serviceSrid: 3857,
            maxFeatures: 1000,
            rlsFingerprint: "rls",
            fieldMaskFingerprint: "mask",
            z: 4,
            y: 5,
            x: 6);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
