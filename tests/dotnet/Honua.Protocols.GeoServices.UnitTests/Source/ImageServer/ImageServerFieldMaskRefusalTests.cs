// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
[Operation(Operations.Query)]
public sealed class ImageServerFieldMaskRefusalTests
{
    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();
    private readonly DefaultHttpContext _context;

    public ImageServerFieldMaskRefusalTests()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException()));
        _context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(_graphProvider);
            services.AddSingleton(maskSource);
        });
        _rasterStore.GetRasterInfoAsync(1, 100, Arg.Any<CancellationToken>())
            .Returns(ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1));
        _rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>())
            .Returns(ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1));
        _rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata> { [100] = new() { RasterDataId = 100 } });
    }

    [UnitTest]
    public async Task FindAsync_FieldMaskRefusesLayer_ReturnsForbidden()
    {
        var handler = new ImageServerFindHandler(
            _graphProvider, Substitute.For<IImageServerCatalogReader>(), NullLogger<ImageServerFindHandler>.Instance);

        var result = await handler.FindAsync(_context, 1, PointValues("toGeometry"), CancellationToken.None);

        await AssertGeoServicesErrorAsync(_context, result, StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task IdentifyAsync_FieldMaskRefusesLayer_ReturnsForbidden()
    {
        var handler = new ImageServerIdentifyHandler(
            _graphProvider, _rasterStore, Substitute.For<IZarrPointSliceReader>(), NullLogger<ImageServerIdentifyHandler>.Instance);
        var request = new IdentifyRequest { Geometry = "0,0", GeometryType = "esriGeometryPoint" };

        var result = await handler.IdentifyAsync(_context, 1, request, CancellationToken.None);

        await AssertGeoServicesErrorAsync(_context, result, StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task MeasureAsync_FieldMaskRefusesLayer_ReturnsForbidden()
    {
        var handler = new ImageServerMeasureHandler(_rasterStore, NullLogger<ImageServerMeasureHandler>.Instance);
        var values = PointValues("fromGeometry");
        values["measureOperation"] = ImageServerMeasureHandler.OperationPoint;

        var result = await handler.MeasureAsync(_context, 1, values, CancellationToken.None);

        await AssertGeoServicesErrorAsync(_context, result, StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task GetImageSupportDataAsync_FieldMaskRefusesLayer_ReturnsForbidden()
    {
        var handler = new ImageServerRasterItemHandler(_rasterStore, NullLogger<ImageServerRasterItemHandler>.Instance);

        var result = await handler.GetImageSupportDataAsync(_context, 1, 100, CancellationToken.None);

        await AssertGeoServicesErrorAsync(_context, result, StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task ValidateMosaicAndTimeAsync_FieldMaskRefusesLayer_ReturnsForbidden()
    {
        var snapshot = await _graphProvider.GetCurrentAsync(CancellationToken.None);
        var layer = ImageServerV2Lookups.FindByStorageLayerId(snapshot, 1, _context)!.Value;

        var result = await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
            _context, layer.Resource, default, "masked", CancellationToken.None);

        await AssertGeoServicesErrorAsync(_context, result!, StatusCodes.Status403Forbidden);
    }

    private static Dictionary<string, StringValues> PointValues(string geometryParameter)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            [geometryParameter] = "{\"x\":0,\"y\":0,\"spatialReference\":{\"wkid\":4326}}",
            ["geometryType"] = "esriGeometryPoint",
            ["f"] = "json",
        };
}
