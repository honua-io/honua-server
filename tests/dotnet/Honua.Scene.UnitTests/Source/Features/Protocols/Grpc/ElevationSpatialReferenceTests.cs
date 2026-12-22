// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class ElevationSpatialReferenceTests
{
    [UnitTest]
    public async Task GetElevation_LatestWkidWithoutWkid_SamplesThatSrid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        var response = await service.GetElevation(PointRequest(new Proto.SpatialReference { LatestWkid = 3857 }), CreateCallContext());

        response.NoData.Should().BeTrue();
        elevation.PointSrid.Should().Be(3857);
    }

    [UnitTest]
    public async Task GetElevation_ExplicitWkidWithoutLatestWkid_SamplesThatSrid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        await service.GetElevation(PointRequest(new Proto.SpatialReference { Wkid = 3857 }), CreateCallContext());

        elevation.PointSrid.Should().Be(3857);
    }

    [UnitTest]
    public async Task GetElevation_LatestWkidAndWkid_PrefersLatestWkid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        await service.GetElevation(
            PointRequest(new Proto.SpatialReference { Wkid = 3857, LatestWkid = 4326 }, x: 4.5, y: 0),
            CreateCallContext());

        elevation.PointSrid.Should().Be(4326);
    }

    [UnitTest]
    public async Task GetElevation_KnownWkt_SamplesDetectedSrid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        await service.GetElevation(
            PointRequest(new Proto.SpatialReference { Wkt = "PROJCS[\"Web Mercator\", AUTHORITY[\"EPSG\",\"3857\"]]" }),
            CreateCallContext());

        elevation.PointSrid.Should().Be(3857);
    }

    [UnitTest]
    public async Task GetElevation_UnresolvedWkt_RejectsInsteadOfSamplingWgs84()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        var act = () => service.GetElevation(
            PointRequest(new Proto.SpatialReference { Wkt = "LOCAL_CS[\"unknown\"]" }),
            CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        elevation.PointCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task GetElevation_UnsupportedLatestWkid_DoesNotFallThroughToWkid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        var act = () => service.GetElevation(
            PointRequest(new Proto.SpatialReference { Wkid = 4326, LatestWkid = 9999 }),
            CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        elevation.PointCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task GetElevationProfile_LatestWkid_SamplesThatSrid()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationProfileRequest
        {
            LayerId = 1,
            SpatialReference = new Proto.SpatialReference { LatestWkid = 3857 },
            SampleCount = 2,
        };
        var path = new Proto.CoordinateSequence();
        path.Coords.Add(new Proto.Coordinate { X = 1, Y = 2 });
        path.Coords.Add(new Proto.Coordinate { X = 3, Y = 4 });
        request.Line = new Proto.PolylineGeometry();
        request.Line.Paths.Add(path);

        await service.GetElevationProfile(request, CreateCallContext());

        elevation.ProfileSrid.Should().Be(3857);
    }

    [UnitTest]
    public async Task GetElevation_ProtectedLayerWithoutAuth_RejectsBeforeWktDetection()
    {
        var elevation = new RecordingElevationService();
        var crsDetection = new WktCrsDetection();
        var service = new HonuaElevationGrpcService(
            elevation,
            new SupportedCrsRegistry(),
            crsDetection,
            Options.Create(new LimitsOptions()),
            NullLogger<HonuaElevationGrpcService>.Instance);

        var act = () => service.GetElevation(
            PointRequest(new Proto.SpatialReference { Wkt = "PROJCS[\"Web Mercator\", AUTHORITY[\"EPSG\",\"3857\"]]" }),
            CreateProtectedCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        crsDetection.WktCalls.Should().Be(0);
        elevation.PointCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task GetElevationProfile_ExceedingMaxVerticesPerGeometry_ThrowsInvalidArgument()
    {
        var elevation = new RecordingElevationService();
        var limits = new LimitsOptions { Geometry = new GeometryLimits { MaxVerticesPerGeometry = 3 } };
        var service = new HonuaElevationGrpcService(
            elevation,
            new SupportedCrsRegistry(),
            new WktCrsDetection(),
            Options.Create(limits),
            NullLogger<HonuaElevationGrpcService>.Instance);
        var path = new Proto.CoordinateSequence();
        for (var i = 0; i < 4; i++)
        {
            path.Coords.Add(new Proto.Coordinate { X = i, Y = i });
        }
        var request = new Proto.GetElevationProfileRequest
        {
            LayerId = 1,
            Line = new Proto.PolylineGeometry(),
            SampleCount = 2,
        };
        request.Line.Paths.Add(path);

        var act = () => service.GetElevationProfile(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        exception.Which.Status.Detail.Should().Contain("exceeds the configured maximum");
    }

    [UnitTest]
    public async Task GetElevation_DistinctStorageBinding_QueriesResolvedStorageLayerId()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);

        await service.GetElevation(
            PointRequest(new Proto.SpatialReference { LatestWkid = 4326 }, x: 4.5, y: 0),
            CreateCallContext(storageLayerId: 42));

        elevation.PointLayerId.Should().Be(42);
    }

    [UnitTest]
    public async Task GetElevationProfile_DistinctStorageBinding_QueriesResolvedStorageLayerId()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationProfileRequest
        {
            LayerId = 1,
            SpatialReference = new Proto.SpatialReference { LatestWkid = 4326 },
            SampleCount = 2,
        };
        var path = new Proto.CoordinateSequence();
        path.Coords.Add(new Proto.Coordinate { X = 1, Y = 2 });
        path.Coords.Add(new Proto.Coordinate { X = 3, Y = 4 });
        request.Line = new Proto.PolylineGeometry();
        request.Line.Paths.Add(path);

        await service.GetElevationProfile(request, CreateCallContext(storageLayerId: 42));

        elevation.ProfileLayerId.Should().Be(42);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0, 180.1, 0)]
    [InlineData(0, -180.1, 0)]
    [InlineData(0, 0, 90.1)]
    [InlineData(0, 0, -90.1)]
    [InlineData(4326, 200, 10)]
    [InlineData(4326, 10, 95)]
    [Trait("Category", "Unit")]
    public async Task GetElevation_OutOfRangeWgs84Coordinates_ThrowsInvalidArgument(int wkid, double x, double y)
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            LayerId = 1,
            Point = new Proto.PointGeometry { X = x, Y = y },
        };
        if (wkid > 0)
        {
            request.SpatialReference = new Proto.SpatialReference { Wkid = wkid };
        }

        var act = () => service.GetElevation(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        elevation.PointCalls.Should().Be(0);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0, 180.1, 0)]
    [InlineData(0, 0, -91)]
    [InlineData(4326, -181, 0)]
    [InlineData(4326, 0, 90.5)]
    [Trait("Category", "Unit")]
    public async Task GetElevationProfile_OutOfRangeWgs84Coordinates_ThrowsInvalidArgument(int wkid, double x, double y)
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var path = new Proto.CoordinateSequence();
        path.Coords.Add(new Proto.Coordinate { X = 0, Y = 0 });
        path.Coords.Add(new Proto.Coordinate { X = x, Y = y });
        var request = new Proto.GetElevationProfileRequest
        {
            LayerId = 1,
            Line = new Proto.PolylineGeometry(),
            SampleCount = 2,
        };
        request.Line.Paths.Add(path);
        if (wkid > 0)
        {
            request.SpatialReference = new Proto.SpatialReference { Wkid = wkid };
        }

        var act = () => service.GetElevationProfile(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        elevation.ProfileCalls.Should().Be(0);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("dem")]
    [InlineData("DEM")]
    [InlineData("imagery")]
    [InlineData("dem-publication")]
    [InlineData("1")]
    [Trait("Category", "Unit")]
    public async Task GetElevation_MatchingDatasetId_SamplesLayer(string datasetId)
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            DatasetId = datasetId,
            LayerId = 1,
            Point = new Proto.PointGeometry { X = 4.5, Y = 0 },
        };

        var response = await service.GetElevation(request, CreateCallContext());

        response.NoData.Should().BeTrue();
        elevation.PointCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task GetElevation_NumericDatasetIdWithDistinctStorageBinding_SamplesStorageLayer()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            DatasetId = "1",
            LayerId = 1,
            Point = new Proto.PointGeometry { X = 4.5, Y = 0 },
        };

        var response = await service.GetElevation(request, CreateCallContext(storageLayerId: 42));

        response.NoData.Should().BeTrue();
        elevation.PointLayerId.Should().Be(42);
    }

    [UnitTest]
    public async Task GetElevation_AdvertisedPublicationPath_SamplesLayer()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            DatasetId = "elevation/dem-north",
            LayerId = 1,
            Point = new Proto.PointGeometry { X = 4.5, Y = 0 },
        };

        var response = await service.GetElevation(request, BuildCallContext(new AccessPolicy { AllowAnonymous = true }, storageLayerId: 1, path: "elevation/dem-north"));

        response.NoData.Should().BeTrue();
        elevation.PointCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task GetElevation_MismatchedDatasetId_ThrowsNotFound()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            DatasetId = "other-dataset",
            LayerId = 1,
            Point = new Proto.PointGeometry { X = 4.5, Y = 0 },
        };

        var act = () => service.GetElevation(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.NotFound);
        elevation.PointCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task GetElevationProfile_MismatchedDatasetId_ThrowsNotFound()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var path = new Proto.CoordinateSequence();
        path.Coords.Add(new Proto.Coordinate { X = 0, Y = 0 });
        path.Coords.Add(new Proto.Coordinate { X = 1, Y = 1 });
        var request = new Proto.GetElevationProfileRequest
        {
            DatasetId = "other-dataset",
            LayerId = 1,
            Line = new Proto.PolylineGeometry(),
            SampleCount = 2,
        };
        request.Line.Paths.Add(path);

        var act = () => service.GetElevationProfile(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.NotFound);
        elevation.ProfileCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task GetElevation_MismatchedDatasetIdOnProtectedLayer_ThrowsUnauthenticated()
    {
        var elevation = new RecordingElevationService();
        var service = CreateService(elevation);
        var request = new Proto.GetElevationRequest
        {
            DatasetId = "other-dataset",
            LayerId = 1,
            Point = new Proto.PointGeometry { X = 4.5, Y = 0 },
        };

        var act = () => service.GetElevation(request, CreateProtectedCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        elevation.PointCalls.Should().Be(0);
    }

    private static HonuaElevationGrpcService CreateService(RecordingElevationService elevation)
        => new(
            elevation,
            new SupportedCrsRegistry(),
            new WktCrsDetection(),
            Options.Create(new LimitsOptions()),
            NullLogger<HonuaElevationGrpcService>.Instance);

    private static Proto.GetElevationRequest PointRequest(
        Proto.SpatialReference spatialReference,
        double x = 500_000,
        double y = 0)
        => new()
        {
            LayerId = 1,
            Point = new Proto.PointGeometry { X = x, Y = y },
            SpatialReference = spatialReference,
        };

    private static TestServerCallContext CreateCallContext(int storageLayerId = 1)
        => BuildCallContext(new AccessPolicy { AllowAnonymous = true }, storageLayerId);

    private static TestServerCallContext CreateProtectedCallContext(int storageLayerId = 1)
        => BuildCallContext(new AccessPolicy { AllowAnonymous = false }, storageLayerId);

    private static TestServerCallContext BuildCallContext(AccessPolicy accessPolicy, int storageLayerId, string? path = null)
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "dem",
                "dem",
                MetadataV2ObjectType.RasterDataset,
                accessPolicy: accessPolicy)
            .AddStorageBinding("dem-binding", "dem", "dem", storageLayerId: storageLayerId)
            .AddService("imagery", "imagery", protocols: [ServiceProtocols.Elevation])
            .AddPublication("dem-publication", "imagery", "dem", path: path, layerIndex: 1, isPrimary: true)
            .BuildProvider();
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(provider)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var context = new TestServerCallContext();
        context.UserState["__HttpContext"] = new DefaultHttpContext
        {
            RequestServices = services,
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity()),
        };
        return context;
    }

    private sealed class RecordingElevationService : IElevationService
    {
        public int? PointLayerId { get; private set; }

        public int? PointSrid { get; private set; }

        public int PointCalls { get; private set; }

        public int? ProfileLayerId { get; private set; }

        public int ProfileSrid { get; private set; }

        public int ProfileCalls { get; private set; }

        public Task<ElevationPointResult> QueryPointAsync(
            int layerId,
            double x,
            double y,
            int? srid,
            RasterMergeStrategy mergeStrategy,
            CancellationToken cancellationToken = default)
        {
            PointCalls++;
            PointLayerId = layerId;
            PointSrid = srid;
            return Task.FromResult(new ElevationPointResult
            {
                NoData = true,
                OutOfBounds = true,
                LayerId = layerId,
                RasterIds = [],
                X = x,
                Y = y,
                QuerySrid = srid,
            });
        }

        public Task<ElevationProfileResult> QueryProfileAsync(
            int layerId,
            byte[] lineWkb,
            int lineSrid,
            ProfileSamplingOptions options,
            RasterMergeStrategy mergeStrategy,
            CancellationToken cancellationToken = default)
        {
            ProfileCalls++;
            ProfileLayerId = layerId;
            ProfileSrid = lineSrid;
            return Task.FromResult(new ElevationProfileResult
            {
                Samples = [],
                LineLengthMeters = 0,
                SampleCount = 0,
                LayerId = layerId,
                RasterIds = [],
                IsAllNoData = true,
            });
        }
    }

    private sealed class SupportedCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(srid is 4326 or 3857);
    }

    private sealed class WktCrsDetection : ICrsDetectionService
    {
        public int WktCalls { get; private set; }

        public Task<int?> DetectFromPrjAsync(string prjContent, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public Task<int?> DetectFromWktAsync(string wktContent, CancellationToken cancellationToken = default)
        {
            WktCalls++;
            return Task.FromResult<int?>(wktContent.Contains("3857", StringComparison.Ordinal) ? 3857 : null);
        }

        public int? DetectFromEpsgCode(string epsgCode) => null;

        public Task<int?> DetectFromGeoJsonCrsAsync(string crsObject, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public Task<int?> DetectFromShapefilePrjAsync(string shapefilePath, CancellationToken cancellationToken = default)
            => Task.FromResult<int?>(null);

        public Task<bool> ValidateSridAsync(int srid, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class TestServerCallContext : ServerCallContext
    {
        private readonly Metadata _responseTrailers = new();

        protected override string MethodCore => "/geospatial.v1.ElevationService/GetElevation";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => _responseTrailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
            Task.CompletedTask;
    }
}
