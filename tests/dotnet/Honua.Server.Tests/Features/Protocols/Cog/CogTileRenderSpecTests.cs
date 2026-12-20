// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogTileRenderSpecTests
{
    [UnitTest]
    public void BindQuery_ValidExpressionAndRescale_IgnoresNonRenderAsyncFlag()
    {
        var query = BuildQuery(new Dictionary<string, StringValues>
        {
            ["async"] = "true",
            ["expression"] = "(b1-b2)/(b1+b2)",
            ["rescale"] = "-1,1",
        });

        var result = CogTileRenderProcessor.BindQuery(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeFalse();
        result.Spec.Expression.Should().NotBeNull();
        result.Spec.CanonicalHash.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public void BindQuery_UnsupportedParameter_ReturnsBindFailure()
    {
        var query = BuildQuery(new Dictionary<string, StringValues>
        {
            ["color_formula"] = "gamma rgb 1.5",
        });

        var result = CogTileRenderProcessor.BindQuery(query);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTest]
    public void Apply_NdviExpressionWithRescale_ProducesScaledSingleBandOutput()
    {
        var metadata = CreateMetadata(width: 2, height: 1, bandCount: 2);
        byte[] samples = [100, 0, 50, 150];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "(b1-b2)/(b1+b2)",
            ["rescale"] = "-1,1",
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BandCount.Should().Be(1);
        rendered.Metadata.BitsPerSample.Should().Be(8);
        rendered.Samples.Should().Equal(255, 64);
    }

    [UnitTest]
    public void Apply_BandSelection_ReordersRequestedBands()
    {
        var metadata = CreateMetadata(width: 1, height: 1, bandCount: 3);
        byte[] samples = [10, 20, 30];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = new(["3", "1"]),
        }));

        var rendered = CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!);

        rendered.Should().NotBeNull();
        rendered!.Metadata.BandCount.Should().Be(2);
        rendered.Samples.Should().Equal(30, 10);
    }

    [UnitTest]
    public void Apply_OutOfRangeBand_ReturnsNull()
    {
        var metadata = CreateMetadata(width: 1, height: 1, bandCount: 2);
        byte[] samples = [10, 20];
        var bound = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["bidx"] = "3",
        }));

        CogTileRenderProcessor.Apply(metadata, samples, bound.Spec!).Should().BeNull();
    }

    [UnitTest]
    public void BindQuery_DifferentExpressions_ProduceDistinctCanonicalHashes()
    {
        var first = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1+b2",
        }));
        var second = CogTileRenderProcessor.BindQuery(BuildQuery(new Dictionary<string, StringValues>
        {
            ["expression"] = "b1-b2",
        }));

        first.Spec!.CanonicalHash.Should().NotBe(second.Spec!.CanonicalHash);
    }

    [UnitTest]
    public async Task HandleTileAsync_UnsupportedRenderParameter_ReturnsBadRequest()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [],
            Substitute.For<ICogMetadataReader>(),
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance);
        var service = new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = Substitute.For<ICogStore>(),
            Resolver = resolver,
            GraphProvider = Substitute.For<IMetadataV2GraphProvider>(),
            LayerAccessAuthorizer = Substitute.For<ILayerAccessAuthorizer>(),
            ProblemWriter = new CogUnsupportedProblemWriter(
                new NativeGeoprocessingWorkers(Substitute.For<IExecutionJobDefinitionRegistry>())),
        });
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?color_formula=gamma%20rgb%201.5");

        var result = await service.HandleTileAsync(
            new CogTileRouteInput
            {
                Context = context,
                Id = 1,
                TileMatrixSetId = "WebMercatorQuad",
                Z = 0,
                X = 0,
                Y = 0,
                Format = "png",
            },
            CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static QueryCollection BuildQuery(Dictionary<string, StringValues> values)
        => new(values);

    private static CogMetadata CreateMetadata(int width, int height, int bandCount) => new(
        Width: width,
        Height: height,
        BandCount: bandCount,
        PixelType: "uint8",
        Srid: 3857,
        Compression: "NONE",
        TileWidth: width,
        TileHeight: height,
        OverviewLevels: [],
        Extent: new RasterExtent { XMin = 0, YMin = 0, XMax = width, YMax = height, Srid = 3857 });
}
