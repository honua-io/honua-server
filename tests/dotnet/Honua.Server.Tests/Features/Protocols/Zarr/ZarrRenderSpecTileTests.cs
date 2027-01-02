// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Zarr;
using Honua.Server.Tests.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.Zarr)]
[Operation(Operations.Tile)]
public sealed class ZarrRenderSpecTileTests
{
    private const int LayerId = 7;
    private const string RootPath = "cubes/render-spec";
    private const double WorldExtent = SpatialConstants.WebMercatorExtent;

    // protects=non-uint8 Zarr tiles with colormapName and no rescale return 400 rescale_required without reading chunks while default requests stay 200.
    // fails_when=non-uint8 tiles silently clip or default Zarr tiles fail; no_claim=COG routes covered by CogRenderSpecGoldenTests.
    [UnitTest]
    public async Task HandleAsync_Float32WithoutRescale_Returns400RescaleRequiredAndDefaultStaysByteIdentical()
    {
        var harness = await CreateHarnessAsync();

        var refused = await harness.GetTileAsync("?colormapName=viridis");
        refused.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        using (var doc = JsonDocument.Parse(refused.Body))
        {
            doc.RootElement.GetProperty("code").GetString().Should().Be(RasterRenderErrorCodes.RescaleRequired);
            doc.RootElement.GetProperty("parameters").EnumerateArray().Select(static e => e.GetString()).Should().Equal("rescale");
        }

        harness.ReadCount.Should().Be(0, "validation must reject rescale_required before reading Zarr chunks");

        var baseline = await harness.GetTileAsync(string.Empty);
        baseline.StatusCode.Should().Be(StatusCodes.Status200OK);
        baseline.ETag.Should().NotBeNullOrWhiteSpace();
        baseline.CacheControl.Should().BeEmpty();
        using var decoded = SKBitmap.Decode(baseline.Body);
        decoded.Width.Should().Be(256);
        decoded.Height.Should().Be(256);
    }

    // protects=Zarr aliases and JSON expressions match byte-for-byte, colormaps vary ETag and bytes, and 0/0 masks alpha 0; fails_when=Zarr
    // ignores RasterRenderSpec, shares ETags across colormaps, or draws division-by-zero pixels; no_claim=cross-variable expressions.
    [UnitTest]
    public async Task HandleAsync_RenderParameters_RenderColormapsAliasesExpressionsAndMaskDivisionByZero()
    {
        var harness = await CreateHarnessAsync();

        var canonical = await harness.GetTileAsync("?bands=1&rescale=0,100&colormapName=viridis");
        var alias = await harness.GetTileAsync("?bidx=1&rescale=0,100&colormap_name=viridis");
        var terrain = await harness.GetTileAsync("?bands=1&rescale=0,100&colormapName=terrain");
        var infixExpr = await harness.GetTileAsync("?expression=b1*2&rescale=0,200&colormapName=viridis");
        var jsonExpr = await harness.GetTileAsync("?expressionJson=[\"*\",[\"band\",1],2]&rescale=0,200&colormapName=viridis");
        var divZero = await harness.GetTileAsync("?expression=b1/(b1-b1)&rescale=-1,1&colormapName=rdylgn");

        canonical.StatusCode.Should().Be(StatusCodes.Status200OK);
        canonical.CacheControl.Should().Be("no-store");
        canonical.Body.Should().Equal(alias.Body);
        canonical.ETag.Should().Be(alias.ETag);
        canonical.Body.Should().NotEqual(terrain.Body);
        canonical.ETag.Should().NotBe(terrain.ETag);
        infixExpr.Body.Should().Equal(jsonExpr.Body);
        infixExpr.ETag.Should().Be(jsonExpr.ETag);

        divZero.StatusCode.Should().Be(StatusCodes.Status200OK);
        using var divZeroBitmap = SKBitmap.Decode(divZero.Body);
        divZeroBitmap.Pixels.Should().OnlyContain(static pixel => pixel.Alpha == 0);
    }

    // protects=Zarr bilinear resampling, nodata override, and return_mask=false take effect through ZarrTileBlockBuilder; fails_when=bilinear
    // matches nearest, nodata override fails to mask cells, or return_mask=false leaves alpha 0; no_claim=default Zarr rendering.
    [UnitTest]
    public async Task HandleAsync_BilinearNoDataOverrideAndReturnMaskFalse_ModifyRenderedPixels()
    {
        var harness = await CreateHarnessAsync();

        var nearest = await harness.GetTileAsync("?rescale=0,100&resampling=nearest");
        var bilinear = await harness.GetTileAsync("?rescale=0,100&resampling=bilinear");
        var masked = await harness.GetTileAsync("?rescale=0,100&nodata=0");
        var opaque = await harness.GetTileAsync("?rescale=0,100&nodata=0&return_mask=false");

        nearest.StatusCode.Should().Be(StatusCodes.Status200OK);
        bilinear.StatusCode.Should().Be(StatusCodes.Status200OK);
        bilinear.Body.Should().NotEqual(nearest.Body);

        using var maskedBitmap = SKBitmap.Decode(masked.Body);
        using var opaqueBitmap = SKBitmap.Decode(opaque.Body);
        maskedBitmap.GetPixel(0, 0).Alpha.Should().Be(0);
        opaqueBitmap.GetPixel(0, 0).Should().Be(new SKColor(0, 0, 0, 255));
        maskedBitmap.GetPixel(255, 255).Alpha.Should().Be(255);
    }

    [UnitTest]
    public async Task HandleAsync_BilinearAdjacentSingleCellTiles_InterpolateAcrossBordersWithoutSeams()
    {
        var harness = await CreateHarnessAsync();

        var nearestLeft = await harness.GetTileAsync("?rescale=0,100&resampling=nearest", (2, 1, 1));
        var bilinearLeft = await harness.GetTileAsync("?rescale=0,100&resampling=bilinear", (2, 1, 1));
        var bilinearRight = await harness.GetTileAsync("?rescale=0,100&resampling=bilinear", (2, 2, 1));

        nearestLeft.StatusCode.Should().Be(StatusCodes.Status200OK);
        bilinearLeft.StatusCode.Should().Be(StatusCodes.Status200OK);
        bilinearRight.StatusCode.Should().Be(StatusCodes.Status200OK);
        bilinearLeft.Body.Should().NotEqual(nearestLeft.Body, "zoomed-in single-cell bilinear tile must blend with neighbour cells");

        using var leftBitmap = SKBitmap.Decode(bilinearLeft.Body);
        using var rightBitmap = SKBitmap.Decode(bilinearRight.Body);
        var leftCenter = leftBitmap.GetPixel(128, 128).Red;
        var leftSeam = leftBitmap.GetPixel(255, 128).Red;
        var rightSeam = rightBitmap.GetPixel(0, 128).Red;
        var rightCenter = rightBitmap.GetPixel(128, 128).Red;

        leftSeam.Should().BeGreaterThan(leftCenter, "east edge of left tile must ramp toward right neighbour cell");
        rightSeam.Should().BeLessThan(rightCenter, "west edge of right tile must ramp toward left neighbour cell");
        Math.Abs(rightSeam - leftSeam).Should().BeLessThanOrEqualTo(1, "adjacent bilinear tiles must meet seamlessly across their shared edge");

        var nearestPlan = await harness.GetTilePlanAsync("?rescale=0,100&resampling=nearest", (2, 1, 1));
        var bilinearPlan = await harness.GetTilePlanAsync("?rescale=0,100&resampling=bilinear", (2, 1, 1));
        using var nearestDoc = JsonDocument.Parse(nearestPlan.Body);
        using var bilinearDoc = JsonDocument.Parse(bilinearPlan.Body);
        nearestDoc.RootElement.GetProperty("totals").GetProperty("estimated_output_bytes").GetInt64().Should().Be(4);
        bilinearDoc.RootElement.GetProperty("totals").GetProperty("estimated_output_bytes").GetInt64().Should().Be(36);
    }

    [UnitTest]
    public async Task HandleAsync_BilinearTileAtExactByteLimit_IsServedAndPlannedWithItsMargin()
    {
        const long tileCellBytes = 1024 * 1024 * sizeof(float);
        const long marginedCellBytes = 1025 * 1025 * sizeof(float);
        const string bilinear = "?rescale=0,100&resampling=bilinear";
        var harness = await CreateHarnessAsync(gridSize: 2048);

        var tile = await harness.GetTileAsync(bilinear, (1, 0, 0));
        var nearestPlan = await harness.GetTilePlanAsync("?rescale=0,100&resampling=nearest", (1, 0, 0));
        var bilinearPlan = await harness.GetTilePlanAsync(bilinear, (1, 0, 0));

        tile.StatusCode.Should().Be(StatusCodes.Status200OK);
        ReadPlan(nearestPlan.Body).Should().Be(("allow", tileCellBytes));
        ReadPlan(bilinearPlan.Body).Should().Be(("allow", marginedCellBytes));
    }

    [UnitTheory]
    [InlineData(RasterAdmissionOptions.DefaultMaxRanges, 1024)]
    [InlineData(17 * 17, 1025)]
    public async Task HandleAsync_BilinearTileUnderAdmissionRangeBudget_DropsOnlyAMarginThatBreaksIt(
        int maxRanges,
        int expectedCellsPerAxis)
    {
        const string bilinear = "?rescale=0,100&resampling=bilinear";
        var admission = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions { MaxRanges = maxRanges });
        var harness = await CreateHarnessAsync(gridSize: 2048, chunkSize: 64, admission);

        var tile = await harness.GetTileAsync(bilinear, (1, 0, 0));
        var plan = await harness.GetTilePlanAsync(bilinear, (1, 0, 0));

        tile.StatusCode.Should().Be(StatusCodes.Status200OK);
        ReadPlan(plan.Body).Should().Be(("allow", (long)expectedCellsPerAxis * expectedCellsPerAxis * sizeof(float)));
    }

    private static (string? Outcome, long OutputBytes) ReadPlan(byte[] body)
    {
        using var plan = JsonDocument.Parse(body);
        return (
            plan.RootElement.GetProperty("decision").GetProperty("outcome").GetString(),
            plan.RootElement.GetProperty("totals").GetProperty("estimated_output_bytes").GetInt64());
    }

    // protects=conflicting, unsupported, and invalid expressions on Zarr return structured 400 codes with parameters and locations; fails_when=Zarr
    // returns plain text or drops code, parameters, position, or jsonPointer; no_claim=HTTP 401 behavior on anonymous requests.
    [UnitTheory]
    [InlineData("?bands=1&bidx=2", "conflicting_parameter", "bands,bidx|")]
    [InlineData("?color_formula=gamma%20rgb%201.5", "unsupported_parameter", "color_formula|")]
    [InlineData("?format=jpeg", "unsupported_parameter", "format|")]
    [InlineData("?expression=b1%2B*2", "expression_invalid", "expression|3")]
    [InlineData("?expressionJson=[\"band\",0]", "expression_invalid", "expressionJson|/1")]
    [InlineData("?bands=2&rescale=0,100", "invalid_parameter", "bands|")]
    public async Task HandleAsync_RefusedRenderParameter_ReturnsStructured400Problem(
        string queryString,
        string expectedCode,
        string expectedContract)
    {
        var contractParts = expectedContract.Split('|');
        var harness = await CreateHarnessAsync();

        var response = await harness.GetTileAsync(queryString);

        response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        using var doc = JsonDocument.Parse(response.Body);
        doc.RootElement.GetProperty("code").GetString().Should().Be(expectedCode);
        doc.RootElement.GetProperty("parameters").EnumerateArray().Select(static e => e.GetString()!).Should().Equal(contractParts[0].Split(','));
        if (contractParts[1].Length > 0)
        {
            var prop = contractParts[1].StartsWith('/') ? "jsonPointer" : "position";
            doc.RootElement.GetProperty(prop).ToString().Should().Be(contractParts[1]);
        }

        harness.ReadCount.Should().Be(0);
    }

    // protects=Zarr tile plan exposes render_spec_hash when non-default, omits it for default, and refuses invalid render specs; fails_when=default
    // plan schema drifts or invalid/rescale_required specs are allowed by /plan; no_claim=window /plan endpoint.
    [UnitTest]
    public async Task HandleTilePlanAsync_RenderSpec_ReportsHashAndRefusesInvalidOrUnrescaledSpecs()
    {
        var harness = await CreateHarnessAsync();

        var defaultPlan = await harness.GetTilePlanAsync(string.Empty);
        using (var doc = JsonDocument.Parse(defaultPlan.Body))
        {
            doc.RootElement.GetProperty("decision").GetProperty("outcome").GetString().Should().Be("allow");
            doc.RootElement.GetProperty("request").TryGetProperty("render_spec_hash", out _).Should().BeFalse();
        }

        var customPlan = await harness.GetTilePlanAsync("?colormapName=viridis&rescale=0,100");
        using (var doc = JsonDocument.Parse(customPlan.Body))
        {
            doc.RootElement.GetProperty("decision").GetProperty("outcome").GetString().Should().Be("allow");
            doc.RootElement.GetProperty("request").GetProperty("render_spec_hash").GetString().Should().HaveLength(64);
        }

        var refusedPlan = await harness.GetTilePlanAsync("?colormapName=viridis");
        using (var doc = JsonDocument.Parse(refusedPlan.Body))
        {
            doc.RootElement.GetProperty("decision").GetProperty("outcome").GetString().Should().Be("refuse");
            doc.RootElement.GetProperty("decision").GetProperty("refusal_reasons")[0].GetProperty("code").GetString()
                .Should().Be(RasterRenderErrorCodes.RescaleRequired);
        }
    }

    // protects=ZarrTileCacheKey omits renderSpec on default requests and partitions by render spec and caller identity; fails_when=default
    // hash adds renderSpec or distinct callers/schemas/colormaps collide; no_claim=external cloud tile cache persistence.
    [UnitTest]
    public void ZarrTileCacheKey_PreservesDefaultPayloadAndPartitionsByRenderSpecAndCallerIdentity()
    {
        var baseReq = new ZarrTileCacheKeyRequest
        {
            TenantAuthKey = "tenant:1:a",
            StoreId = 10,
            RootVersion = "v1",
            LayerId = LayerId,
            TileMatrixSetId = TileMatrixSetRegistry.WebMercatorQuadId,
            Z = 0,
            X = 0,
            Y = 0,
            Variable = "temperature",
        };

        var baselinePayload = ZarrTileCacheKey.BuildPayload(baseReq);
        baselinePayload.Should().NotContain("renderSpec=");
        ZarrTileCacheKey.BuildPayload(baseReq with { RenderSpecHash = "   " }).Should().Be(baselinePayload);
        ZarrTileCacheKey.BuildDigest(baseReq with { RenderSpecHash = "abc123" })
            .Should().Be(ZarrTileCacheKey.BuildDigest(baseReq with { RenderSpecHash = " ABC123 " }))
            .And.NotBe(ZarrTileCacheKey.BuildDigest(baseReq))
            .And.NotBe(ZarrTileCacheKey.BuildDigest(baseReq with { RenderSpecHash = "def456" }));

        var combinedRole = ResolveAuthKey("tenant-a", "schema-1", [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, "a,b")]);
        var splitRoles = ResolveAuthKey("tenant-a", "schema-1", [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, "a"), new Claim(ClaimTypes.Role, "b")]);
        var otherSchema = ResolveAuthKey("tenant-a", "schema-2", [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, "a"), new Claim(ClaimTypes.Role, "b")]);

        var lowerScope = ResolveAuthKey("tenant-a", "schema-1", [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim("scope", "data:read")]);
        var upperScope = ResolveAuthKey("tenant-a", "schema-1", [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim("scope", "data:READ")]);

        combinedRole.Should().NotBe(splitRoles);
        splitRoles.Should().NotBe(otherSchema);
        lowerScope.Should().NotBe(upperScope);
    }

    private static string ResolveAuthKey(string tenantId, string schema, Claim[] claims)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        var schemaContext = Substitute.For<ISchemaContext>();
        schemaContext.CurrentSchema.Returns(schema);
        using var provider = new ServiceCollection()
            .AddSingleton(tenant)
            .AddSingleton(schemaContext)
            .BuildServiceProvider();
        var ctx = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer")),
        };
        return ZarrTileCacheKey.ResolveTenantAuthKey(ctx);
    }

    private static async Task<ZarrTileHarness> CreateHarnessAsync(
        int gridSize = 4,
        int chunkSize = 1024,
        IRasterAdmissionPolicy? admission = null)
    {
        var (registration, reader) = await CreateRegistrationAndReaderAsync(gridSize, chunkSize);
        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(LayerId, Arg.Any<CancellationToken>()).Returns([registration]);

        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-zarr", "zarr-layer", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("binding-zarr", "res-zarr", "test.zarr", storageLayerId: LayerId, storageType: MetadataV2StorageType.Zarr)
            .AddService("svc-zarr", "zarr-service")
            .AddPublication("pub-zarr", "svc-zarr", "res-zarr", layerIndex: LayerId, storageBindingId: "binding-zarr")
            .BuildProvider();

        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var service = new ZarrTileService(
            graph,
            CreateAllowingAuthorizer(),
            store,
            new ZarrSubsetReader(),
            [reader],
            registry,
            NullLogger<ZarrEndpointsLog>.Instance,
            Options.Create(new LimitsOptions()));
        return new ZarrTileHarness(service, reader, admission);
    }

    private static async Task<(ZarrRegistration Registration, RecordingRangeReader Reader)> CreateRegistrationAndReaderAsync(
        int gridSize,
        int chunkSize)
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: RootPath,
            rows: gridSize,
            cols: gridSize,
            chunkRows: Math.Min(gridSize, chunkSize),
            chunkCols: Math.Min(gridSize, chunkSize),
            sample: static (row, col) => (row * 25f) + (col * 5f),
            srid: 3857,
            xMin: -WorldExtent,
            yMin: -WorldExtent,
            xMax: WorldExtent,
            yMax: WorldExtent);
        var innerReader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(innerReader, "bucket", RootPath);
        var registration = new ZarrRegistration
        {
            Id = 11,
            LayerId = LayerId,
            Name = "render-spec-cube",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = RootPath,
            RootVersion = "rv-1",
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        return (registration, new RecordingRangeReader(innerReader));
    }

    private static ILayerAccessAuthorizer CreateAllowingAuthorizer()
    {
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<MetadataV2Layer>(), Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        return authorizer;
    }

    private sealed class ZarrTileHarness(
        ZarrTileService service,
        RecordingRangeReader reader,
        IRasterAdmissionPolicy? admission)
    {
        public int ReadCount => reader.Reads.Count;

        public async Task<(int StatusCode, byte[] Body, string ETag, string CacheControl)> GetTileAsync(
            string queryString,
            (int Z, int X, int Y)? tile = null)
        {
            var (z, x, y) = tile ?? (0, 0, 0);
            using var provider = BuildRequestServices();
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Request.Path = $"/api/v1/datacubes/{LayerId}/tiles/WebMercatorQuad/{z}/{x}/{y}";
            context.Request.QueryString = new QueryString(queryString);
            context.Response.Body = new MemoryStream();

            var result = await service.HandleAsync(context, LayerId, TileMatrixSetRegistry.WebMercatorQuadId, z, x, y, CancellationToken.None);
            await result.ExecuteAsync(context);
            return (
                context.Response.StatusCode,
                ((MemoryStream)context.Response.Body).ToArray(),
                context.Response.Headers.ETag.ToString(),
                context.Response.Headers.CacheControl.ToString());
        }

        public async Task<(int StatusCode, byte[] Body)> GetTilePlanAsync(
            string queryString,
            (int Z, int X, int Y)? tile = null)
        {
            var (z, x, y) = tile ?? (0, 0, 0);
            using var provider = BuildRequestServices();
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Request.Path = $"/api/v1/datacubes/{LayerId}/tiles/WebMercatorQuad/{z}/{x}/{y}/plan";
            context.Request.QueryString = new QueryString(queryString);
            context.Response.Body = new MemoryStream();

            var target = new ZarrTileRouteTarget
            {
                LayerId = LayerId,
                TileMatrixSetId = TileMatrixSetRegistry.WebMercatorQuadId,
                Z = z,
                X = x,
                Y = y,
            };
            var result = await service.HandleTilePlanAsync(context, target, CancellationToken.None);
            await result.ExecuteAsync(context);
            return (context.Response.StatusCode, ((MemoryStream)context.Response.Body).ToArray());
        }

        private ServiceProvider BuildRequestServices()
        {
            var services = new ServiceCollection().AddLogging();
            if (admission is not null)
            {
                services.AddSingleton(admission);
            }

            return services.BuildServiceProvider();
        }
    }
}
