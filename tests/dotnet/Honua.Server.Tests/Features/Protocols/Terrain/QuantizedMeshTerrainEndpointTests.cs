// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Scene.Terrain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.Terrain;

[Collection("Database")]
[Protocol(TestProtocols.Terrain)]
public sealed class QuantizedMeshTerrainEndpointTests : IAsyncLifetime
{
    private const string ProblemJson = "application/problem+json";

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_OutsideCoverage_ReturnsNoContent()
    {
        await using var heldRasters = await TerrainTestRasters.HoldSouthEastQuadrantAsync(_fixture, 50);

        // Geographic TMS z1 x0 y1 spans lon -180..-90, lat 0..90; the seed covers only lon 0..180, lat below 0.
        var response = await _fixture.Client.GetAsync("/terrain/0/1/0/1.terrain");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithSourceNoData_ReturnsNoContent()
    {
        await using var heldRasters = await TerrainTestRasters.HoldAllSourceNoDataAsync(_fixture);

        var response = await _fixture.Client.GetAsync("/terrain/0/0/0/0.terrain");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithCollectionName_ResolvesDataset()
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 77);

        var tile = await ReadMeshAsync("/terrain/Test%20Layer/0/1/0.terrain");

        tile.Header.MaximumHeight.Should().BeApproximately(77f, 0.5f);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithExtensionsQuery_ReturnsNormalsExtension()
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 250);

        var response = await _fixture.Client.GetAsync("/terrain/0/1/0/1.terrain?extensions=octvertexnormals");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.Parameters
            .Should().Contain(parameter => parameter.Name == "extensions" && parameter.Value == "octvertexnormals");
        var tile = QuantizedMeshTileReader.Read(await response.Content.ReadAsByteArrayAsync());
        tile.OctEncodedNormals.Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithNormalsRefusedByZeroQuality_OmitsNormalsExtension()
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 250);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/terrain/0/1/0/1.terrain");
        request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse(
            "application/vnd.quantized-mesh;extensions=octvertexnormals;q=0"));
        request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse("application/vnd.quantized-mesh"));
        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.Parameters.Should().NotContain(parameter => parameter.Name == "extensions");
        var tile = QuantizedMeshTileReader.Read(await response.Content.ReadAsByteArrayAsync());
        tile.OctEncodedNormals.Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData("/terrain/0/23/0/0.terrain")]
    [InlineData("/terrain/0/0/-1/0.terrain")]
    [InlineData("/terrain/0/0/0/1.terrain")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithCoordinatesOutsideLimits_ReturnsBadRequest(string path)
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 1);

        var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be(ProblemJson);
    }

    [IntegrationTheory]
    [InlineData("/terrain/999999/0/0/0.terrain")]
    [InlineData("/terrain/no-such-collection/0/0/0.terrain")]
    [InlineData("/terrain/no-such-collection/layer.json")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    [Endpoint("GET /terrain/{datasetId}/layer.json")]
    public async Task GetQuantizedMesh_WithUnknownDataset_ReturnsNotFound(string path)
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 1);

        var response = await _fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be(ProblemJson);
    }

    [IntegrationTheory]
    [InlineData("/terrain/0/0/0/0.terrain")]
    [InlineData("/terrain/0/layer.json")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    [Endpoint("GET /terrain/{datasetId}/layer.json")]
    public async Task GetQuantizedMesh_WhenTerrainProtocolDisabled_ReturnsNotFound(string path)
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 1);
        var anonymous = new AccessPolicy { AllowAnonymous = true };
        _fixture.UpdateV2ServiceMetadata(
            WebAppFixture.TestServiceId,
            enabledProtocols: TerrainTestRasters.ProtocolsWithoutTerrain,
            accessPolicy: anonymous);

        try
        {
            var response = await _fixture.Client.GetAsync(path);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            _fixture.UpdateV2ServiceMetadata(
                WebAppFixture.TestServiceId,
                enabledProtocols: TerrainTestRasters.AllProtocols,
                accessPolicy: anonymous);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithUnknownSourceCrs_ReturnsUnprocessableEntity()
    {
        await using var heldRasters = await TerrainTestRasters.HoldUnknownCrsAsync(_fixture);

        await AssertCrsRefusedAsync("/terrain/0/0/0/0.terrain");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithUnregisteredPositiveSourceCrs_ReturnsUnprocessableEntity()
    {
        await using var heldRasters = await TerrainTestRasters.HoldUnregisteredCrsAsync(_fixture);

        await AssertCrsRefusedAsync("/terrain/0/0/0/0.terrain");
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /terrain/{datasetId}/layer.json")]
    public async Task GetTerrainLayerJson_WithCollectionName_AdvertisesCollectionTileTemplate()
    {
        await using var heldRasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 12);

        var response = await _fixture.Client.GetAsync("/terrain/Test%20Layer/layer.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("tiles").EnumerateArray()
            .Select(static tile => tile.GetString())
            .Should().ContainSingle()
            .Which.Should().Contain("{z}/{x}/{y}.terrain");
        json.RootElement.GetProperty("scheme").GetString().Should().Be("tms");
        json.RootElement.GetProperty("projection").GetString().Should().Be("EPSG:4326");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.png")]
    public async Task GetTerrainRgbTile_WithPolarGeographicDem_ClipsToWebMercatorAndReturnsTile()
    {
        var polarSeed = new RasterSeed(
            Name: "polar-4326-dem",
            Width: 4,
            Height: 2,
            UpperLeftX: -180,
            UpperLeftY: 90,
            ScaleX: 90,
            ScaleY: -90,
            Value: 150,
            AcquisitionDate: RasterIntegrationTestData.WestAcquisition,
            CreatedAt: RasterIntegrationTestData.WestAcquisition,
            Srid: 4326);
        await using var heldRasters = await RasterIntegrationTestData.HoldLayerRastersAsync(_fixture, WebAppFixture.TestLayerId, polarSeed);

        var response = await _fixture.Client.GetAsync("/terrain/0/0/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var decoded = MiniPngDecoder.Decode(await response.Content.ReadAsByteArrayAsync());
        var center = decoded.Pixel(decoded.Width / 2, decoded.Height / 2);
        center.A.Should().Be(255);
        DecodeTerrainRgbElevation(center).Should().BeApproximately(150.0, 0.1);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.png")]
    public async Task GetTerrainRgbTile_WithPoleContainingPolarStereographicDem_ReturnsSampledElevation()
    {
        var southPolarSeed = new RasterSeed(
            Name: "south-polar-3031-dem",
            Width: 4,
            Height: 4,
            UpperLeftX: -3_000_000,
            UpperLeftY: 3_800_000,
            ScaleX: 1_500_000,
            ScaleY: -1_500_000,
            Value: 225,
            AcquisitionDate: RasterIntegrationTestData.WestAcquisition,
            CreatedAt: RasterIntegrationTestData.WestAcquisition,
            Srid: 3031);
        await using var heldRasters = await RasterIntegrationTestData.HoldLayerRastersAsync(_fixture, WebAppFixture.TestLayerId, southPolarSeed);

        var response = await _fixture.Client.GetAsync("/terrain/0/0/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var decoded = MiniPngDecoder.Decode(await response.Content.ReadAsByteArrayAsync());
        var opaqueElevations = ReadOpaqueTerrainRgbElevations(decoded);
        opaqueElevations.Should().NotBeEmpty();
        opaqueElevations.Should().OnlyContain(static elevation => Math.Abs(elevation - 225.0) <= 0.1);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithWideProjectedDemCurvedEdge_SamplesNorthernCurvedStrip()
    {
        var utmSeed = new RasterSeed(
            Name: "utm32n-wide-dem",
            Width: 6,
            Height: 1,
            UpperLeftX: 200_000,
            UpperLeftY: 5_000_000,
            ScaleX: 100_000,
            ScaleY: -50_000,
            Value: 320,
            AcquisitionDate: RasterIntegrationTestData.WestAcquisition,
            CreatedAt: RasterIntegrationTestData.WestAcquisition,
            Srid: 32632);
        await using var heldRasters = await RasterIntegrationTestData.HoldLayerRastersAsync(_fixture, WebAppFixture.TestLayerId, utmSeed);

        var tile = await ReadMeshAsync("/terrain/0/13/8601/6149.terrain");

        tile.Header.MaximumHeight.Should().BeApproximately(320f, 0.5f);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    public async Task GetTerrainQuantizedMeshTile_WithAntimeridianProjectedDem_SamplesBothSidesOfAntimeridian()
    {
        var antimeridianSeed = new RasterSeed(
            Name: "utm60n-antimeridian-dem",
            Width: 4,
            Height: 2,
            UpperLeftX: 700_000,
            UpperLeftY: 5_050_000,
            ScaleX: 20_000,
            ScaleY: -50_000,
            Value: 410,
            AcquisitionDate: RasterIntegrationTestData.WestAcquisition,
            CreatedAt: RasterIntegrationTestData.WestAcquisition,
            Srid: 32660);
        await using var heldRasters = await RasterIntegrationTestData.HoldLayerRastersAsync(_fixture, WebAppFixture.TestLayerId, antimeridianSeed);

        var eastSideTile = await ReadMeshAsync("/terrain/0/10/2047/768.terrain");
        var westSideTile = await ReadMeshAsync("/terrain/0/10/0/768.terrain");

        eastSideTile.Header.MaximumHeight.Should().BeApproximately(410f, 0.5f);
        westSideTile.Header.MaximumHeight.Should().BeApproximately(410f, 0.5f);
    }

    private async Task AssertCrsRefusedAsync(string path)
    {
        var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("CRS");
    }

    private async Task<QuantizedMeshTile> ReadMeshAsync(string path)
    {
        var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentEncoding.Should().Contain("gzip");
        return QuantizedMeshTileReader.Read(await response.Content.ReadAsByteArrayAsync());
    }

    private static double DecodeTerrainRgbElevation((byte R, byte G, byte B, byte A) pixel)
        => -10000.0 + ((pixel.R * 65536.0) + (pixel.G * 256.0) + pixel.B) * 0.1;

    private static List<double> ReadOpaqueTerrainRgbElevations(MiniPngDecoder.DecodedImage decoded)
    {
        var elevations = new List<double>();
        for (var offset = 0; offset < decoded.Rgba.Length; offset += 4)
        {
            if (decoded.Rgba[offset + 3] == 255)
            {
                elevations.Add(DecodeTerrainRgbElevation(
                    (decoded.Rgba[offset], decoded.Rgba[offset + 1], decoded.Rgba[offset + 2], 255)));
            }
        }

        return elevations;
    }
}
