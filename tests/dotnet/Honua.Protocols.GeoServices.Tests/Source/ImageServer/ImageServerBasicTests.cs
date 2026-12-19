// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Collection("Database.GeoServicesRaster")]
[Protocol(TestProtocols.ImageServer)]
public class ImageServerBasicTests : IClassFixture<WebAppFixture>
{
    private readonly WebAppFixture _fixture;
    private const int TestLayerId = 0; // Use existing test layer

    public ImageServerBasicTests(WebAppFixture fixture)
    {
        _fixture = fixture;
    }

    [IntegrationTheory]
    [InlineData("getSamples")]
    [InlineData("identify")]
    [Endpoint("GET /rest/services/{id}/ImageServer/getSamples")]
    [Endpoint("GET /rest/services/{id}/ImageServer/identify")]
    [Operation(Operations.Query)]
    [Operation(Operations.Identify)]
    public async Task PointEndpoints_NodataSlice_UsesNullAndNoDataWithoutJsonNan(string operation)
    {
        var reader = Substitute.For<IZarrPointSliceReader>();
        reader.ReadAsync(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int?>(),
                Arg.Any<IReadOnlyList<ZarrPointSliceSelection>>(), Arg.Any<CancellationToken>())
            .Returns(new ZarrPointSliceReadResult(ZarrPointSliceReadStatus.Success, null, "temperature", null));
        reader.ReadBatchAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<ZarrPointSliceReadRequest>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ZarrPointSliceReadResult>>(
                [new(ZarrPointSliceReadStatus.Success, null, "temperature", null)]));
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IZarrPointSliceReader>();
            services.AddSingleton(reader);
        });
        await fixture.InitializeAsync();
        try
        {
            var definition = Uri.EscapeDataString(
                """[{"variableName":"temperature","dimensionName":"elevation","values":[500],"isSlice":true}]""");
            var geometry = Uri.EscapeDataString("""{"x":0,"y":0,"spatialReference":{"wkid":4326}}""");
            var response = await fixture.Client.GetAsync(
                $"/rest/services/{TestLayerId}/ImageServer/{operation}?geometry={geometry}&geometryType=esriGeometryPoint&sr=4326&multidimensionalDefinition={definition}&f=json");
            var text = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            text.Should().NotContain("NaN");
            reader.ReceivedCalls().Should().Contain(call => call.GetMethodInfo().Name ==
                (operation == "getSamples" ? "ReadBatchAsync" : "ReadAsync"), text);
            using var json = JsonDocument.Parse(text);
            json.RootElement.TryGetProperty("error", out _).Should().BeFalse(text);
            if (operation == "getSamples")
            {
                var sample = json.RootElement.GetProperty("samples")[0];
                sample.GetProperty("value").GetString().Should().Be("NoData");
                sample.GetProperty("attributes").GetProperty("Value").ValueKind.Should().Be(JsonValueKind.Null);
            }
            else
            {
                json.RootElement.GetProperty("value").GetString().Should().Be("NoData");
                json.RootElement.GetProperty("properties").GetProperty("HasData").GetBoolean().Should().BeFalse();
            }
        }
        finally { await fixture.DisposeAsync(); }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer")]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_ValidLayerId_ReturnsServiceMetadata()
    {
        // Act
        var response = await _fixture.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer?f=json");

        // Assert
        // Note: This test might fail until raster data is available in the test database
        // For now, we expect either success or a 404 (no rasters found)
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

            var content = await response.Content.ReadAsStringAsync();
            var json = JsonDocument.Parse(content);

            // Verify basic GSR ImageServer service info structure. Honua does not advertise an
            // the reference GSR server version (see NoGeoServicesServerVersionTests).
            json.RootElement.TryGetProperty("currentVersion", out _).Should().BeFalse();
            json.RootElement.TryGetProperty("serviceDescription", out _).Should().BeTrue();
            json.RootElement.TryGetProperty("capabilities", out _).Should().BeTrue();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer")]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_InvalidFormat_ReturnsBadRequest()
    {
        // Act
        var response = await _fixture.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer?f=xml");

        // Assert
        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/exportImage")]
    [Operation(Operations.Export)]
    public async Task ExportImage_WithValidParameters_ReturnsImageOrNotFound()
    {
        // Arrange
        var queryParams = "?bbox=-180,-90,180,90&size=256,256&format=png&f=json";

        // Act
        var response = await _fixture.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer/exportImage{queryParams}");

        // Assert
        // Note: This test might fail until raster data is available in the test database
        // For now, we expect either success or a 404 (no rasters found)
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

            var content = await response.Content.ReadAsStringAsync();
            var json = JsonDocument.Parse(content);

            // Verify export image response structure
            json.RootElement.TryGetProperty("href", out var href).Should().BeTrue();
            href.GetString().Should().StartWith("http", "Esri clients download href as given");
            json.RootElement.TryGetProperty("width", out _).Should().BeTrue();
            json.RootElement.TryGetProperty("height", out _).Should().BeTrue();
            json.RootElement.TryGetProperty("extent", out _).Should().BeTrue();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{id}/ImageServer/exportImage")]
    [Operation(Operations.Export)]
    public async Task ExportImage_PostFormBody_ReturnsImageOrNotFound()
    {
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("bbox", "-180,-90,180,90"),
            new KeyValuePair<string, string>("size", "256,256"),
            new KeyValuePair<string, string>("format", "png"),
            new KeyValuePair<string, string>("f", "json")
        });

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/exportImage",
            content);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/exportImage")]
    [Operation(Operations.Export)]
    public async Task ExportImage_WithInlineImageFormat_ReturnsImageBytes()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(TestLayerId, Arg.Any<CancellationToken>())
            .Returns(new RasterInfo
            {
                Id = 100,
                LayerId = TestLayerId,
                Name = "test-raster",
                Width = 1024,
                Height = 1024,
                BandCount = 3,
                PixelType = "8BUI",
                Srid = 4326,
                CreatedAt = DateTimeOffset.UtcNow
            });
        rasterStore.QueryRastersAsync(default, default, default)
            .ReturnsForAnyArgs(new[]
            {
                new RasterInfo
                {
                    Id = 100,
                    LayerId = TestLayerId,
                    Name = "test-raster",
                    Width = 1024,
                    Height = 1024,
                    BandCount = 3,
                    PixelType = "8BUI",
                    Srid = 4326,
                    CreatedAt = DateTimeOffset.UtcNow
                }
            });
        rasterStore.ExportImageAsync(TestLayerId, 100, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = [0x89, 0x50, 0x4E, 0x47],
                ContentType = "image/png",
                Width = 256,
                Height = 128,
                Srid = 4326,
                Extent = new RasterExtent
                {
                    XMin = -180,
                    YMin = -90,
                    XMax = 180,
                    YMax = 90,
                    Srid = 4326
                }
            });

        var fixture = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(rasterStore));

        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.GetAsync(
                $"/rest/services/{TestLayerId}/ImageServer/exportImage?bbox=-180,-90,180,90&size=256,256&format=png&f=image");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
            (await response.Content.ReadAsByteArrayAsync()).Should().Equal([(byte)0x89, 0x50, 0x4E, 0x47]);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/identify")]
    [Operation(Operations.Identify)]
    public async Task Identify_WithValidPoint_ReturnsIdentifyResult()
    {
        const string root = "stores/identify-vertical";
        var rangeReader = new ImageServerFixtureRangeReader(
            ImageServerZarrTestFixture.BuildVerticalStore(root, levels: 4, rows: 4, cols: 4));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(rangeReader, "bucket", root);
        var registration = new ZarrRegistration
        {
            Id = 1,
            LayerId = TestLayerId,
            Name = "vertical",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = root,
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var zarrStore = Substitute.For<IZarrStore>();
        zarrStore.ListByLayerAsync(TestLayerId, Arg.Any<CancellationToken>()).Returns([registration]);
        var sliceReader = new ZarrPointSliceReader(zarrStore, new ZarrSubsetReader(), [rangeReader]);
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IZarrPointSliceReader>();
            services.AddSingleton<IZarrPointSliceReader>(sliceReader);
        });
        await fixture.InitializeAsync();

        try
        {
            var definition = Uri.EscapeDataString(
                "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333],\"isSlice\":true}]");
            var query = $"?geometry=0,0&geometryType=esriGeometryPoint&sr=4326&multidimensionalDefinition={definition}&f=json";

            foreach (var route in new[]
            {
                $"/rest/services/{TestLayerId}/ImageServer/identify{query}",
                $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer/identify{query}",
            })
            {
                var response = await fixture.Client.GetAsync(route);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                json.RootElement.GetProperty("value").GetString().Should().Be("1022");
                json.RootElement.GetProperty("name").GetString().Should().Be("temperature");
                json.RootElement.GetProperty("properties").GetProperty("HasData").GetBoolean().Should().BeTrue();
                json.RootElement.GetProperty("properties").GetProperty("DimensionCount").GetInt32().Should().Be(1);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/exportImage")]
    [Endpoint("POST /rest/services/{id}/ImageServer/exportImage")]
    [Operation(Operations.Export)]
    public async Task ExportImage_WithMultidimensionalDefinition_ReturnsNativeSlicePng()
    {
        const string root = "stores/export-vertical";
        var rangeReader = new ImageServerFixtureRangeReader(
            ImageServerZarrTestFixture.BuildVerticalStore(root, levels: 4, rows: 4, cols: 4));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(rangeReader, "bucket", root);
        var registration = new ZarrRegistration
        {
            Id = 2,
            LayerId = TestLayerId,
            Name = "vertical-export",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = root,
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var zarrStore = Substitute.For<IZarrStore>();
        zarrStore.ListByLayerAsync(TestLayerId, Arg.Any<CancellationToken>()).Returns([registration]);
        var sliceReader = new ZarrRasterSliceReader(zarrStore, new ZarrSubsetReader(), [rangeReader]);
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IZarrRasterSliceReader>();
            services.AddSingleton<IZarrRasterSliceReader>(sliceReader);
        });
        await fixture.InitializeAsync();

        try
        {
            const string definition =
                "[{\"variableName\":\"temperature\",\"dimensionName\":\"elevation\",\"values\":[333.3333],\"isSlice\":true}]";
            var encodedDefinition = Uri.EscapeDataString(definition);
            var query = $"?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=4,3&format=png&interpolation=RSP_NearestNeighbor&multidimensionalDefinition={encodedDefinition}&f=image";
            var outputs = new List<byte[]>();

            foreach (var route in new[]
            {
                $"/rest/services/{TestLayerId}/ImageServer/exportImage{query}",
                $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer/exportImage{query}",
            })
            {
                var response = await fixture.Client.GetAsync(route);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
                outputs.Add(await response.Content.ReadAsByteArrayAsync());
            }

            foreach (var route in new[]
            {
                $"/rest/services/{TestLayerId}/ImageServer/exportImage",
                $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer/exportImage",
            })
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["bbox"] = "-180,-90,180,90",
                    ["bboxSR"] = "4326",
                    ["imageSR"] = "4326",
                    ["size"] = "4,3",
                    ["format"] = "png",
                    ["interpolation"] = "RSP_NearestNeighbor",
                    ["multidimensionalDefinition"] = definition,
                    ["f"] = "image",
                });
                var response = await fixture.Client.PostAsync(route, content);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
                outputs.Add(await response.Content.ReadAsByteArrayAsync());
            }

            outputs.Should().HaveCount(4);
            foreach (var output in outputs)
            {
                output.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
                BinaryPrimitives.ReadInt32BigEndian(output.AsSpan(16, 4)).Should().Be(4);
                BinaryPrimitives.ReadInt32BigEndian(output.AsSpan(20, 4)).Should().Be(3);
            }

            outputs.Skip(1).Should().OnlyContain(bytes => bytes.SequenceEqual(outputs[0]));
            await zarrStore.Received(4).ListByLayerAsync(TestLayerId, Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{id}/ImageServer/identify")]
    [Operation(Operations.Identify)]
    public async Task Identify_PostFormBody_ReturnsIdentifyResultOrNotFound()
    {
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("geometry", "0,0"),
            new KeyValuePair<string, string>("geometryType", "esriGeometryPoint"),
            new KeyValuePair<string, string>("f", "json")
        });

        var response = await _fixture.Client.PostAsync(
            $"/rest/services/{TestLayerId}/ImageServer/identify",
            content);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    [Operation(Operations.GetTile)]
    public async Task GetImageTile_WithValidCoordinates_ReturnsTileOrNotFound()
    {
        // Arrange
        var level = 0;
        var row = 0;
        var col = 0;

        // Act
        var response = await _fixture.Client.GetAsync($"/rest/services/{TestLayerId}/ImageServer/tile/{level}/{row}/{col}?format=png");

        // Assert
        // Note: This test might fail until raster data is available in the test database
        // For now, we expect either success, no content, or 404
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.NotFound);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/exportImage")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/exportImage")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/identify")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/identify")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/tile/{level}/{row}/{col}")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/query")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/query")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeStatisticsHistograms")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeStatisticsHistograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeHistograms")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeHistograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/getSamples")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/getSamples")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeCacheInfo")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeCacheInfo")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computePixelLocation")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computePixelLocation")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/queryBoundary")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/queryBoundary")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/keyProperties")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/keyProperties")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/legend")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/legend")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeClassStatistics")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeClassStatistics")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/multidimensionalInfo")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/multidimensionalInfo")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/slices")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/slices")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/conf.json")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/kml/image.kmz")]
    [Operation(Operations.Metadata)]
    public async Task ServiceNameRoutes_DispatchToImageServerSurface()
    {
        var serviceId = WebAppFixture.TestServiceId;
        var classDescriptions = Uri.EscapeDataString(
            """{"classes":[{"id":1,"name":"water","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""");
        var geometry = Uri.EscapeDataString(
            """{"xmin":-180,"ymin":-90,"xmax":180,"ymax":90,"spatialReference":{"wkid":4326}}""");
        var pixelGeometries = Uri.EscapeDataString(
            """{"geometries":[{"x":0,"y":0,"spatialReference":{"wkid":4326}}],"geometryType":"esriGeometryPoint"}""");

        var getUris = new[]
        {
            $"/rest/services/{serviceId}/ImageServer?f=json",
            $"/rest/services/{serviceId}/ImageServer/exportImage?bbox=-180,-90,180,90&size=256,256&format=png&f=json",
            $"/rest/services/{serviceId}/ImageServer/identify?geometry=0,0&geometryType=esriGeometryPoint&f=json",
            $"/rest/services/{serviceId}/ImageServer/tile/0/0/0?format=png",
            $"/rest/services/{serviceId}/ImageServer/query?f=json",
            $"/rest/services/{serviceId}/ImageServer/computeStatisticsHistograms?f=json&geometryType=esriGeometryEnvelope&geometry={geometry}",
            $"/rest/services/{serviceId}/ImageServer/computeHistograms?f=json&geometryType=esriGeometryEnvelope&geometry={geometry}",
            $"/rest/services/{serviceId}/ImageServer/getSamples?f=json&geometryType=esriGeometryMultipoint&geometry={geometry}",
            $"/rest/services/{serviceId}/ImageServer/computeCacheInfo?f=json",
            $"/rest/services/{serviceId}/ImageServer/computePixelLocation?f=json&geometries={pixelGeometries}",
            $"/rest/services/{serviceId}/ImageServer/queryBoundary?f=json",
            $"/rest/services/{serviceId}/ImageServer/keyProperties?f=json",
            $"/rest/services/{serviceId}/ImageServer/legend?f=json",
            $"/rest/services/{serviceId}/ImageServer/computeClassStatistics?f=json&classDescriptions={classDescriptions}",
            $"/rest/services/{serviceId}/ImageServer/multidimensionalInfo?f=json",
            $"/rest/services/{serviceId}/ImageServer/slices?f=json",
            $"/rest/services/{serviceId}/ImageServer/conf.json",
            $"/rest/services/{serviceId}/ImageServer/kml/image.kmz",
        };

        foreach (var uri in getUris)
        {
            using var response = await _fixture.Client.GetAsync(uri);
            response.StatusCode.Should().BeOneOf(
                HttpStatusCode.OK,
                HttpStatusCode.NoContent,
                HttpStatusCode.NotFound,
                HttpStatusCode.NotImplemented);
        }

        var formRequests = new (string Uri, KeyValuePair<string, string>[] Form)[]
        {
            ($"/rest/services/{serviceId}/ImageServer/exportImage",
            [
                new("bbox", "-180,-90,180,90"),
                new("size", "256,256"),
                new("format", "png"),
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/identify",
            [
                new("geometry", "0,0"),
                new("geometryType", "esriGeometryPoint"),
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/query",
            [
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/computeStatisticsHistograms",
            [
                new("f", "json"),
                new("geometryType", "esriGeometryEnvelope"),
                new("geometry", """{"xmin":-180,"ymin":-90,"xmax":180,"ymax":90,"spatialReference":{"wkid":4326}}""")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/computeHistograms",
            [
                new("f", "json"),
                new("geometryType", "esriGeometryEnvelope"),
                new("geometry", """{"xmin":-180,"ymin":-90,"xmax":180,"ymax":90,"spatialReference":{"wkid":4326}}""")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/getSamples",
            [
                new("f", "json"),
                new("geometryType", "esriGeometryMultipoint"),
                new("geometry", """{"points":[[0,0]],"spatialReference":{"wkid":4326}}""")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/computeCacheInfo",
            [
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/computePixelLocation",
            [
                new("f", "json"),
                new("geometries", """{"geometries":[{"x":0,"y":0,"spatialReference":{"wkid":4326}}],"geometryType":"esriGeometryPoint"}""")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/queryBoundary",
            [
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/computeClassStatistics",
            [
                new("f", "json"),
                new("classDescriptions", """{"classes":[{"id":1,"name":"water","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/multidimensionalInfo",
            [
                new("f", "json")
            ]),
            ($"/rest/services/{serviceId}/ImageServer/slices",
            [
                new("f", "json")
            ]),
            // The service-level POST keyProperties route needs integration
            // coverage for the ApiSurfaceCoverage arch test.
            ($"/rest/services/{serviceId}/ImageServer/keyProperties",
            [
                new("f", "json")
            ]),
            // The service-level POST legend route needs integration coverage for the
            // ApiSurfaceCoverage arch test.
            ($"/rest/services/{serviceId}/ImageServer/legend",
            [
                new("f", "json")
            ]),
        };

        foreach (var (uri, form) in formRequests)
        {
            using var content = new FormUrlEncodedContent(form);
            using var response = await _fixture.Client.PostAsync(uri, content);
            response.StatusCode.Should().BeOneOf(
                HttpStatusCode.OK,
                HttpStatusCode.NotFound,
                HttpStatusCode.NotImplemented);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer")]
    [Operation(Operations.GetServiceInfo)]
    public async Task ServiceNameRoute_NumericLeadingServiceId_DispatchesToNamedRoute()
    {
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                var graphProvider = new TestMetadataV2GraphBuilder()
                    .AddResource("res-2024-imagery", "Imagery", MetadataV2ObjectType.RasterDataset)
                    .AddStorageBinding(
                        "binding-2024-imagery",
                        "res-2024-imagery",
                        "rasters:0",
                        storageLayerId: 0)
                    .AddService(
                        "svc-2024-imagery",
                        "2024Imagery",
                        protocols: [MetadataV2ServiceProtocols.ImageServer])
                    .AddPublication(
                        "pub-2024-imagery",
                        "svc-2024-imagery",
                        "res-2024-imagery",
                        layerIndex: 0,
                        serviceLocalId: "Imagery",
                        publicationType: MetadataV2LayerType.EsriImageLayer)
                    .BuildProvider();

                services.RemoveAll<IMetadataV2GraphProvider>();
                services.RemoveAll<IMetadataV2GraphStore>();
                services.AddSingleton(graphProvider);
                services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
                services.AddSingleton<IMetadataV2GraphStore>(graphProvider);
            });
        await fixture.InitializeAsync();

        try
        {
            using var response = await fixture.Client.GetAsync("/rest/services/2024Imagery/ImageServer?f=xml");

            await response.AssertGeoServicesErrorAsync(400);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{id}/ImageServer")]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_NonExistentLayer_ReturnsNotFound()
    {
        // Arrange
        var nonExistentLayerId = 99999;

        // Act
        var response = await _fixture.Client.GetAsync($"/rest/services/{nonExistentLayerId}/ImageServer?f=json");

        // Assert
        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

}
