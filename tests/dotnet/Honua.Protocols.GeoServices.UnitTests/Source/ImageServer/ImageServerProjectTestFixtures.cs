// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

internal static class ImageServerProjectTestFixtures
{
    public static ImageServerProjectHandler CreateProjectHandler(IRasterStore rasterStore)
    {
        return BuildProjectHandler(rasterStore, Substitute.For<ICrsRegistry>());
    }

    public static ImageServerProjectHandler CreateWgs84ProjectHandler(IRasterStore rasterStore)
    {
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(4326, Arg.Any<CancellationToken>()).Returns(true);
        crsRegistry.ResolveBySridAsync(4326, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition("EPSG:4326", 4326, AxisOrder.EastNorth, true));
        return BuildProjectHandler(rasterStore, crsRegistry);
    }

    private static ImageServerProjectHandler BuildProjectHandler(IRasterStore rasterStore, ICrsRegistry crsRegistry)
    {
        var opService = Substitute.For<IGeometryOperationService>();
        var crsDetection = Substitute.For<ICrsDetectionService>();
        var datumCatalog = Substitute.For<IDatumTransformationCatalog>();
        var projection = new ImageServerCoordinateProjection(
            new SpatialReferenceResolver(crsDetection, crsRegistry),
            datumCatalog);
        return new ImageServerProjectHandler(
            opService,
            projection,
            NullLogger<ImageServerProjectHandler>.Instance,
            rasterStore);
    }

    public static RasterSensorMetadata BuildMinimalRpcMetadata()
    {
        return new RasterSensorMetadata
        {
            RasterDataId = 1,
            RpcJson = """
            {
                "sampleOffset": 1000, "lineOffset": 800,
                "longOffset": -120.0, "latOffset": 35.0,
                "sampScale": 1000, "lineScl": 800,
                "longScl": 0.05, "latScl": 0.04
            }
            """,
        };
    }

    public static IRasterStore CreateMeasureStore(int srid, RasterSensorMetadata? sensorMetadata = null)
    {
        var store = Substitute.For<IRasterStore>();
        var raster = new RasterInfo
        {
            Id = 1,
            LayerId = 1,
            Name = "dem",
            Width = 256,
            Height = 256,
            BandCount = 3,
            PixelType = "U8",
            Srid = srid,
            SensorMetadata = sensorMetadata,
            Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 10, YMax = 10, Srid = srid },
            CreatedAt = DateTime.UnixEpoch,
        };
        store.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns(raster);
        store.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(sensorMetadata is null
                ? new Dictionary<long, RasterSensorMetadata>()
                : new Dictionary<long, RasterSensorMetadata> { [1] = sensorMetadata });
        return store;
    }
}
