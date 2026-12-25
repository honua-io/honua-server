// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Collection("Database.GeoServicesRaster")]
[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerRawPixelExportTests : IClassFixture<WebAppFixture>
{
    // Keep the shared host and PostgreSQL alive while each case owns its schema and raster seed.
    // A 3-band U8 service over the issue's extent, one stored pixel per output pixel at 64 x 64.
    private const int Size = 64;
    private const int BandCount = 3;
    private const double XMin = -122.5;
    private const double YMin = 37.7;
    private const double XMax = -122.35;
    private const double YMax = 37.84;
    private const double CellX = (XMax - XMin) / Size;
    private const double CellY = (YMax - YMin) / Size;
    private const int NoDataColumn = 4;
    private const int NoDataRow = 8;
    private const string SoapRoute = $"/services/{WebAppFixture.TestServiceId}/ImageServer";
    private static readonly string RestExportRoute = $"/rest/services/{WebAppFixture.TestLayerId}/ImageServer/exportImage";

    [IntegrationTheory]
    [InlineData("esriImageReturnURL")]
    [InlineData("esriImageReturnMimeData")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_EsriImageBsqFullExtent_ReturnsFixturePixelBlock(string returnType)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            using (var info = await PostSoapAsync(fixture, "<GetServiceInfo xmlns=\"http://www.esri.com/schemas/ArcGIS/10.8\" />"))
            {
                info.Be200Ok();
                XDocument.Parse(await info.Content.ReadAsStringAsync()).Descendants()
                    .Single(element => element.Name.LocalName == "SupportBSQ").Value.Should().Be("true");
            }

            // The issue's exact exchange: full extent, 64 x 64, U8, bilinear, no compression,
            // esriMosaicNone.
            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin, YMin, XMax, YMax, Size, Size, "RSP_BilinearInterpolation", returnType));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");
            Child(result, "ImageType").Should().Be("esriImageBSQ");
            Child(result, "ImageWidth").Should().Be("64");
            Child(result, "ImageHeight").Should().Be("64");

            var block = await ReadSoapImageAsync(fixture, result, returnType);
            AssertBsqBlockMatchesFixture(block, 0, 0, Size, Size);
        });
    }

    [IntegrationTheory]
    [InlineData("esriImageReturnURL")]
    [InlineData("esriImageReturnMimeData")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task HonuaServer5559_SoapExportImage_ServiceNoDataOverride_ReturnsFixturePixelBlock(
        string returnType)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin,
                YMin,
                XMax,
                YMax,
                Size,
                Size,
                "RSP_NearestNeighbor",
                returnType,
                "esriNoDataMatchAll"));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");

            var block = await ReadSoapImageAsync(fixture, result, returnType);
            AssertBsqBlockMatchesFixture(block, 0, 0, Size, Size);
            var maskOffset = Size * Size * BandCount;
            var noDataPixelIndex = (NoDataRow * Size) + NoDataColumn;
            (block[maskOffset + (noDataPixelIndex / 8)] & (0x80 >> (noDataPixelIndex % 8)))
                .Should().Be(0, "the stored NoData pixel remains masked");
        });
    }

    [IntegrationTheory]
    [InlineData("esriNoDataMatchAny", "esriImageReturnURL", false)]
    [InlineData("esriNoDataMatchAny", "esriImageReturnMimeData", false)]
    [InlineData("esriNoDataMatchAll", "esriImageReturnURL", false)]
    [InlineData("esriNoDataMatchAll", "esriImageReturnMimeData", false)]
    [InlineData("esriNoDataMatchAny", "esriImageReturnURL", true)]
    [InlineData("esriNoDataMatchAny", "esriImageReturnMimeData", true)]
    [InlineData("esriNoDataMatchAll", "esriImageReturnURL", true)]
    [InlineData("esriNoDataMatchAll", "esriImageReturnMimeData", true)]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_OutputNoDataVectorWithSingleBandSource_PreservesSqlSamplesAndMask(
        string interpretation, string returnType, bool overlaps)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
            await using var insert = connection.CreateCommand();
            // The catalog can retain an older single-band source while the service describes RGB.
            // Exercise both an unused catalog source and the native fixture's overlapping sources.
            insert.CommandText = $"""
                SELECT COUNT(honua.insert_raster_data(
                    rd.layer_id, 'older-single-band',
                    ST_SetUpperLeft(ST_Band({RasterBlockStorage.AssembleRasterSql("rd", "honua")}, 1), @ulx, @uly),
                    NULL, rd.acquisition_date - interval '1 day', FALSE, rd.created_at - interval '1 day'))
                FROM honua.raster_data rd WHERE rd.layer_id = @layerId
                """;
            insert.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
            insert.Parameters.AddWithValue("ulx", overlaps ? XMin : XMax + CellX);
            insert.Parameters.AddWithValue("uly", YMax);
            Convert.ToInt64(await insert.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);

            // Metadata computes whole-catalog statistics: keep the unused source disjoint
            // without making a tiny band-layout fixture allocate a world-sized mosaic.
            await using (var bounds = connection.CreateCommand())
            {
                bounds.CommandText = """
                    SELECT (ST_XMax(extent) - ST_XMin(extent)) / @cellX,
                           (ST_YMax(extent) - ST_YMin(extent)) / @cellY
                    FROM (SELECT ST_Extent(envelope) AS extent
                          FROM honua.raster_data WHERE layer_id = @layerId) AS footprint
                    """;
                bounds.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
                bounds.Parameters.AddWithValue("cellX", CellX);
                bounds.Parameters.AddWithValue("cellY", CellY);
                await using var reader = await bounds.ExecuteReaderAsync();
                (await reader.ReadAsync()).Should().BeTrue();
                reader.GetDouble(0).Should().BeApproximately(overlaps ? Size : (2 * Size) + 1, 1e-8);
                reader.GetDouble(1).Should().BeApproximately(Size, 1e-8);
            }

            using (var info = await PostSoapAsync(fixture, "<GetServiceInfo xmlns=\"http://www.esri.com/schemas/ArcGIS/10.8\" />"))
            {
                info.Be200Ok();
                XDocument.Parse(await info.Content.ReadAsStringAsync()).Descendants()
                    .Single(element => element.Name.LocalName == "BandCount").Value.Should().Be("3");
            }

            await using var readback = connection.CreateCommand();
            readback.CommandText = $"""
                SELECT jsonb_agg(jsonb_build_object('bands', rd.band_count,
                    'nodata', rd.band_nodata[1],
                    'samples', ST_DumpValues({RasterBlockStorage.AssembleRasterSql("rd", "honua")}, 1, false)) ORDER BY rd.band_count)::text
                FROM honua.raster_data rd WHERE rd.layer_id = @layerId
                """;
            readback.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
            using var sql = JsonDocument.Parse((string)(await readback.ExecuteScalarAsync())!);
            sql.RootElement.GetArrayLength().Should().Be(2);
            sql.RootElement[0].GetProperty("bands").GetInt32().Should().Be(1);
            sql.RootElement[1].GetProperty("bands").GetInt32().Should().Be(BandCount);
            foreach (var source in sql.RootElement.EnumerateArray())
            {
                source.GetProperty("nodata").GetDouble().Should().Be(0);
            }

            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin, YMin, XMax, YMax, Size, Size, "RSP_NearestNeighbor", returnType, interpretation));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");
            var block = await ReadSoapImageAsync(fixture, result, returnType);
            AssertBsqBlockMatchesFixture(block, 0, 0, Size, Size);
            for (var row = 0; row < Size; row++)
            {
                for (var column = 0; column < Size; column++)
                {
                    block[(row * Size) + column].Should().Be(
                        (byte)sql.RootElement[1].GetProperty("samples")[row][column].GetDouble());
                }
            }
        });
    }

    [IntegrationTheory]
    [InlineData("AA==", null)]
    [InlineData("AAAAAA==", null)]
    [InlineData("AAcA", null)]
    [InlineData("not-base64", null)]
    [InlineData("AAAA", "missing-nodata")]
    [InlineData("AAAA", "valid-zero")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_UnprovenOutputNoDataVector_DoesNotMaskValidZero(
        string noData, string? sourceScenario)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            if (sourceScenario is not null)
            {
                await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
                await using var insert = connection.CreateCommand();
                insert.CommandText = $"""
                    SELECT COUNT(honua.insert_raster_data(
                        rd.layer_id, 'older-valid-zero',
                        ST_SetBandNoDataValue(ST_SetValue(ST_Band({RasterBlockStorage.AssembleRasterSql("rd", "honua")}, 1), 1, 1, 1, 0), 1, @nodata),
                        NULL, rd.acquisition_date - interval '1 day', FALSE, rd.created_at - interval '1 day'))
                    FROM honua.raster_data rd WHERE rd.layer_id = @layerId
                    """;
                insert.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
                insert.Parameters.Add(new Npgsql.NpgsqlParameter("nodata", NpgsqlTypes.NpgsqlDbType.Double)
                {
                    Value = sourceScenario == "missing-nodata" ? DBNull.Value : 255d
                });
                Convert.ToInt64(await insert.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);
                await using var readback = connection.CreateCommand();
                readback.CommandText = $"""
                    SELECT ST_Value({RasterBlockStorage.AssembleRasterSql("rd", "honua")}, 1, 1, 1, true)
                    FROM honua.raster_data rd WHERE rd.layer_id = @layerId AND rd.name = 'older-valid-zero'
                    """;
                readback.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
                ((double)(await readback.ExecuteScalarAsync())!).Should().Be(0, "SQL declares this zero sample valid");
            }

            var operation = BuildSoapExportImage(XMin, YMin, XMax, YMax, Size, Size,
                "RSP_NearestNeighbor", "esriImageReturnMimeData", "esriNoDataMatchAny")
                .Replace(">AAAA</NoData>", $">{noData}</NoData>", StringComparison.Ordinal);
            using var response = await PostSoapAsync(fixture, operation);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.NotImplemented, body);
            XDocument.Parse(body).Descendants().Should().Contain(element => element.Name.LocalName == "Fault");
        });
    }

    [IntegrationTheory]
    [InlineData("esriNoDataMatchAny", "1", "AA==")]
    [InlineData("esriNoDataMatchAll", "1", "AA==")]
    [InlineData("esriNoDataMatchAny", "2,0,1", "AAAA")]
    [InlineData("esriNoDataMatchAll", "2,0,1", "AAAA")]
    [InlineData("esriNoDataMatchAny", "0,0,0", "AAAA")]
    [InlineData("esriNoDataMatchAll", "0,0,0", "AAAA")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_SelectedBandsNoDataVector_PreservesSqlSamplesAndMask(
        string interpretation, string bandSelection, string noData)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
            using var sql = await SetPartialNoDataAndReadSamplesAsync(connection);
            var operation = XElement.Parse(BuildSoapExportImage(XMin, YMin, XMax, YMax, Size, Size,
                "RSP_NearestNeighbor", "esriImageReturnMimeData", interpretation));
            var description = operation.Elements().Single(element => element.Name.LocalName == "ImageDescription");
            description.Elements().Single(element => element.Name.LocalName == "NoData").Value = noData;
            var selectedBands = bandSelection.Split(',')
                .Select(static band => int.Parse(band, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            description.Add(new XElement(operation.Name.Namespace + "BandSelection",
                selectedBands.Select(band => new XElement(operation.Name.Namespace + "Int", band))));

            using var response = await PostSoapAsync(fixture, operation.ToString(SaveOptions.DisableFormatting));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");
            var block = await ReadSoapImageAsync(fixture, result, "esriImageReturnMimeData");
            const int pixels = Size * Size;
            block.Should().HaveCount((pixels * selectedBands.Length) + ((pixels + 7) / 8));
            for (var row = 0; row < Size; row++)
            {
                for (var column = 0; column < Size; column++)
                {
                    var pixel = (row * Size) + column;
                    var validity = new bool[selectedBands.Length];
                    for (var band = 0; band < selectedBands.Length; band++)
                    {
                        var expected = sql.RootElement[selectedBands[band]];
                        block[(band * pixels) + pixel].Should().Be((byte)expected.GetProperty("samples")[row][column].GetDouble());
                        validity[band] = expected.GetProperty("valid")[row][column].ValueKind != JsonValueKind.Null;
                    }

                    var valid = interpretation == "esriNoDataMatchAny" ? validity.All(value => value) : validity.Any(value => value);
                    var actual = (block[(pixels * selectedBands.Length) + (pixel / 8)] & (0x80 >> (pixel % 8))) != 0;
                    actual.Should().Be(valid, $"SQL-derived selected-band mask at ({column},{row})");
                }
            }
        });
    }

    [IntegrationTheory]
    [InlineData("0", "AAAA", HttpStatusCode.NotImplemented)]
    [InlineData("2,0,1", "AA==", HttpStatusCode.NotImplemented)]
    [InlineData("0,0,0", "AA==", HttpStatusCode.NotImplemented)]
    [InlineData("3", "AA==", HttpStatusCode.BadRequest)]
    [InlineData("-1", "AA==", HttpStatusCode.BadRequest)]
    [InlineData("2147483647", "AA==", HttpStatusCode.BadRequest)]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_InvalidSelectedBandsNoDataVector_ReturnsFault(
        string bandSelection, string noData, HttpStatusCode expectedStatus)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            var operation = XElement.Parse(BuildSoapExportImage(XMin, YMin, XMax, YMax, Size, Size,
                "RSP_NearestNeighbor", "esriImageReturnMimeData", "esriNoDataMatchAny"));
            var description = operation.Elements().Single(element => element.Name.LocalName == "ImageDescription");
            description.Elements().Single(element => element.Name.LocalName == "NoData").Value = noData;
            description.Add(new XElement(operation.Name.Namespace + "BandSelection",
                bandSelection.Split(',').Select(band => new XElement(operation.Name.Namespace + "Int", band))));
            using var response = await PostSoapAsync(fixture, operation.ToString(SaveOptions.DisableFormatting));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(expectedStatus, body);
            XDocument.Parse(body).Descendants().Should().Contain(element => element.Name.LocalName == "Fault");
        });
    }

    [IntegrationTheory]
    [InlineData("esriNoDataMatchAll", "different-band")]
    [InlineData("esriNoDataMatchAll", "missing-band")]
    [InlineData("esriNoDataMatchAll", "mosaic")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_UnprovenNoDataOverride_ReturnsNotImplemented(string interpretation, string scenario)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
            await using var command = connection.CreateCommand();
            command.CommandText = scenario switch
            {
                "partial" => RasterBlockStorage.ReplaceRasterSql("ST_SetValue(rd.raster, 2, @x, @y, 7)", "rd.layer_id = @layerId", "honua"),
                "different-band" => RasterBlockStorage.ReplaceRasterSql("ST_SetBandNoDataValue(rd.raster, 2, 255)", "rd.layer_id = @layerId", "honua"),
                "missing-band" => RasterBlockStorage.ReplaceRasterSql("ST_SetBandNoDataValue(rd.raster, 2, NULL)", "rd.layer_id = @layerId", "honua"),
                _ => $"SELECT COUNT(honua.insert_raster_data(rd.layer_id, 'different-nodata', ST_SetBandNoDataValue(ST_SetBandNoDataValue(ST_SetBandNoDataValue({RasterBlockStorage.AssembleRasterSql("rd", "honua")}, 1, 255), 2, 255), 3, 255), NULL, rd.acquisition_date - interval '1 day', FALSE, rd.created_at)) FROM honua.raster_data rd WHERE rd.layer_id = @layerId"
            };
            command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
            command.Parameters.AddWithValue("x", NoDataColumn + 1);
            command.Parameters.AddWithValue("y", NoDataRow + 1);
            Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);
            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin, YMin, XMax, YMax, Size, Size, "RSP_NearestNeighbor", "esriImageReturnMimeData", interpretation));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.NotImplemented, body);
            XDocument.Parse(body).Descendants().Should().Contain(element => element.Name.LocalName == "Fault");
        });
    }

    [IntegrationTheory]
    [InlineData("esriNoDataMatchAny", "esriImageReturnMimeData")]
    [InlineData("esriNoDataMatchAny", "esriImageReturnURL")]
    [InlineData("esriNoDataMatchAll", "esriImageReturnMimeData")]
    [InlineData("esriNoDataMatchAll", "esriImageReturnURL")]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_StoredNoDataInterpretation_MatchesIndependentSqlSamplesAndMask(string interpretation, string returnType)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
            using var sql = await SetPartialNoDataAndReadSamplesAsync(connection);
            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin, YMin, XMax, YMax, Size, Size, "RSP_NearestNeighbor", returnType, interpretation));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");
            var block = await ReadSoapImageAsync(fixture, result, returnType);
            const int pixels = Size * Size;
            block.Should().HaveCount((pixels * BandCount) + ((pixels + 7) / 8));
            for (var row = 0; row < Size; row++)
            {
                for (var column = 0; column < Size; column++)
                {
                    var pixel = (row * Size) + column;
                    var validity = new bool[BandCount];
                    for (var band = 0; band < BandCount; band++)
                    {
                        var expected = sql.RootElement[band];
                        block[(band * pixels) + pixel].Should().Be((byte)expected.GetProperty("samples")[row][column].GetDouble());
                        validity[band] = expected.GetProperty("valid")[row][column].ValueKind != JsonValueKind.Null;
                    }
                    var valid = interpretation == "esriNoDataMatchAny" ? validity.All(value => value) : validity.Any(value => value);
                    var actual = (block[(pixels * BandCount) + (pixel / 8)] & (0x80 >> (pixel % 8))) != 0;
                    actual.Should().Be(valid, $"SQL per-band validity at {column},{row} with {interpretation}");
                }
            }
        });
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.ImageServer, "ExportImage")]
    [Endpoint("POST /services/{serviceId}/ImageServer")]
    public async Task SoapExportImage_EsriImageBsqTwoByTwoNearestNeighbor_ReturnsPointBlock()
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            // A point read asks for the 2 x 2 block around the point; this one covers the stored
            // NoData pixel and its three valid neighbours.
            const int column = NoDataColumn;
            const int row = NoDataRow;
            using var response = await PostSoapAsync(fixture, BuildSoapExportImage(
                XMin + (column * CellX),
                YMax - ((row + 2) * CellY),
                XMin + ((column + 2) * CellX),
                YMax - (row * CellY),
                2,
                2,
                "RSP_NearestNeighbor",
                "esriImageReturnURL"));
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var result = XDocument.Parse(body).Descendants().Single(element => element.Name.LocalName == "Result");

            var block = await ReadSoapImageAsync(fixture, result, "esriImageReturnURL");
            AssertBsqBlockMatchesFixture(block, column, row, 2, 2);
            (block[^1] & 0x80).Should().Be(0, "the first pixel is the fixture's NoData pixel");
        });
    }

    [IntegrationTheory]
    [InlineData("bsq", "image")]
    [InlineData("bsq", "json")]
    [InlineData("bip", "image")]
    [InlineData("bip", "json")]
    [InlineData("lerc", "image")]
    [InlineData("lerc", "json")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{id}/ImageServer/exportImage")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/exportImage")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/exportImage")]
    public async Task RestExportImage_RawFormatWithNativePixelType_ReturnsFixturePixelBlock(string format, string f)
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            // The issue's REST exchange, plus pixelType=U8: the service's own pixel type is a
            // no-op, not a conversion.
            var query = FormattableString.Invariant(
                $"?bbox={XMin},{YMin},{XMax},{YMax}&bboxSR=4326&size={Size},{Size}&format={format}&pixelType=U8&interpolation=RSP_NearestNeighbor&f={f}");
            using var response = await fixture.Client.GetAsync(RestExportRoute + query);
            byte[] block;
            if (f == "image")
            {
                block = await response.Content.ReadAsByteArrayAsync();
                response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(block));
                response.Content.Headers.ContentType?.MediaType.Should().Be("application/octet-stream");
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync();
                response.StatusCode.Should().Be(HttpStatusCode.OK, body);
                using var json = JsonDocument.Parse(body);
                json.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
                json.RootElement.GetProperty("width").GetInt32().Should().Be(Size);
                json.RootElement.GetProperty("height").GetInt32().Should().Be(Size);
                using var image = await fixture.Client.GetAsync(json.RootElement.GetProperty("href").GetString());
                image.Be200Ok();
                block = await image.Content.ReadAsByteArrayAsync();
            }

            switch (format)
            {
                case "bsq":
                    AssertBsqBlockMatchesFixture(block, 0, 0, Size, Size);
                    break;
                case "bip":
                    AssertBipBlockMatchesFixture(block);
                    break;
                default:
                    AssertLercBlockMatchesFixture(block);
                    break;
            }

            if (f == "image")
            {
                await AssertServiceRouteReturnsAsync(fixture, query, block);
            }
        });
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{id}/ImageServer/exportImage")]
    public async Task RestExportImage_PixelTypeOtherThanNative_IsStillNotImplemented()
    {
        await RunWithFixtureRasterAsync(async fixture =>
        {
            var query = FormattableString.Invariant(
                $"?bbox={XMin},{YMin},{XMax},{YMax}&bboxSR=4326&size={Size},{Size}&format=bsq&pixelType=F32&f=json");
            using var response = await fixture.Client.GetAsync(RestExportRoute + query);

            // GeoServices REST reports errors in the JSON error envelope.
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);
            var error = json.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(501, body);
            error.GetProperty("details")[0].GetString().Should().StartWith("pixelType conversion is not implemented");
        });
    }

    private static async Task AssertServiceRouteReturnsAsync(WebAppFixture fixture, string query, byte[] expected)
    {
        const string route = $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer/exportImage";
        (await fixture.Client.GetByteArrayAsync(route + query)).Should().Equal(expected);

        using var form = new FormUrlEncodedContent(
            QueryHelpers.ParseQuery(query).Select(static field => KeyValuePair.Create(field.Key, field.Value.ToString())));
        using var posted = await fixture.Client.PostAsync(route, form);
        posted.Be200Ok();
        (await posted.Content.ReadAsByteArrayAsync()).Should().Equal(expected);
    }

    private static byte Truth(int band, int column, int row)
    {
        if (column == NoDataColumn && row == NoDataRow)
        {
            return 0;
        }

        // Mirrors the seed expressions below with 1-based [rast.x] = column + 1, [rast.y] = row + 1.
        var x = column + 1;
        var y = row + 1;
        return band switch
        {
            0 => (byte)(1 + (((x * 3) + (y * 5)) % 250)),
            1 => (byte)(1 + (((x * 7) + y) % 250)),
            _ => (byte)(1 + ((x + (y * 11)) % 250)),
        };
    }

    private static bool TruthValid(int column, int row) => column != NoDataColumn || row != NoDataRow;

    private static void AssertBsqBlockMatchesFixture(byte[] block, int column0, int row0, int width, int height)
    {
        var pixels = width * height;
        block.Should().HaveCount((pixels * BandCount) + ((pixels + 7) / 8), "BSQ is U8 samples per band plus a packed mask");
        for (var band = 0; band < BandCount; band++)
        {
            for (var row = 0; row < height; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    var pixel = (row * width) + column;
                    var expected = Truth(band, column0 + column, row0 + row);
                    block[(band * pixels) + pixel].Should().Be(
                        expected, $"band {band + 1}, column {column0 + column}, row {row0 + row}");
                }
            }
        }

        AssertMask(block.AsSpan(pixels * BandCount), column0, row0, width, height);
    }

    private static void AssertBipBlockMatchesFixture(byte[] block)
    {
        const int pixels = Size * Size;
        block.Should().HaveCount((pixels * BandCount) + (pixels / 8));
        for (var pixel = 0; pixel < pixels; pixel++)
        {
            for (var band = 0; band < BandCount; band++)
            {
                block[(pixel * BandCount) + band].Should().Be(
                    Truth(band, pixel % Size, pixel / Size), $"band {band + 1}, pixel {pixel}");
            }
        }

        AssertMask(block.AsSpan(pixels * BandCount), 0, 0, Size, Size);
    }

    private static void AssertLercBlockMatchesFixture(byte[] block)
    {
        var bands = LercTestDecoder.Decode(block, Size, Size);
        bands.Should().HaveCount(BandCount, "LERC carries one blob per band");
        for (var band = 0; band < BandCount; band++)
        {
            for (var pixel = 0; pixel < Size * Size; pixel++)
            {
                var (column, row) = (pixel % Size, pixel / Size);
                bands[band].Valid[pixel].Should().Be(TruthValid(column, row), $"band {band + 1}, pixel {pixel}");
                if (TruthValid(column, row))
                {
                    bands[band].Values[pixel].Should().Be(Truth(band, column, row), $"band {band + 1}, pixel {pixel}");
                }
            }
        }
    }

    private static void AssertMask(ReadOnlySpan<byte> mask, int column0, int row0, int width, int height)
    {
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var pixel = (row * width) + column;
                var valid = (mask[pixel / 8] & (0x80 >> (pixel % 8))) != 0;
                valid.Should().Be(TruthValid(column0 + column, row0 + row), $"mask bit for pixel {pixel}");
            }
        }
    }

    private static string BuildSoapExportImage(
        double xMin,
        double yMin,
        double xMax,
        double yMax,
        int width,
        int height,
        string interpolation,
        string returnType,
        string? noDataInterpretation = null)
        => FormattableString.Invariant($"""
            <ExportImage xmlns="http://www.esri.com/schemas/ArcGIS/10.8"
                         xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                         xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <ImageDescription xsi:type="GeoImageDescription">
                <Compression>None</Compression>
                <Extent xsi:type="EnvelopeN">
                  <XMin>{xMin:R}</XMin><YMin>{yMin:R}</YMin><XMax>{xMax:R}</XMax><YMax>{yMax:R}</YMax>
                  <SpatialReference xsi:type="GeographicCoordinateSystem"><WKID>4326</WKID></SpatialReference>
                </Extent>
                <Height>{height}</Height>
                <Interpolation>{interpolation}</Interpolation>
                <MosaicRule xsi:type="MosaicRule"><MosaicMethod>esriMosaicNone</MosaicMethod></MosaicRule>
                <PixelType>U8</PixelType>
                {(noDataInterpretation is null ? string.Empty : $"<NoData xsi:type=\"xsd:base64Binary\">AAAA</NoData><NoDataInterpretation>{noDataInterpretation}</NoDataInterpretation>")}
                <Width>{width}</Width>
              </ImageDescription>
              <ImageType xsi:type="ImageType">
                <ImageFormat>esriImageBSQ</ImageFormat>
                <ImageReturnType>{returnType}</ImageReturnType>
              </ImageType>
            </ExportImage>
            """);

    private static async Task<HttpResponseMessage> PostSoapAsync(WebAppFixture fixture, string operation)
    {
        var envelope = $"""
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
              <soap:Body>{operation}</soap:Body>
            </soap:Envelope>
            """;
        using var content = new StringContent(envelope, Encoding.UTF8, "text/xml");
        return await fixture.Client.PostAsync(SoapRoute, content);
    }

    private static async Task<byte[]> ReadSoapImageAsync(WebAppFixture fixture, XElement result, string returnType)
    {
        if (returnType == "esriImageReturnMimeData")
        {
            return Convert.FromBase64String(Child(result, "ImageData"));
        }

        using var image = await fixture.Client.GetAsync(Child(result, "ImageURL"));
        image.Be200Ok();
        return await image.Content.ReadAsByteArrayAsync();
    }

    private static string Child(XElement element, string localName)
        => element.Elements().Single(child => child.Name.LocalName == localName).Value;

    private static async Task RunWithFixtureRasterAsync(Func<WebAppFixture, Task> action)
    {
        var fixture = new WebAppFixture();
        await fixture.InitializeAsync();
        try
        {
            // honua.raster_data is process-global: hold the schema-mutation lock across seeding
            // and every request so another collection cannot swap the layer's rasters mid-test.
            await fixture.Postgres.RunUnderSchemaMutationLockAsync(async () =>
            {
                await SeedFixtureRasterAsync(fixture);
                await action(fixture);
            });
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task SeedFixtureRasterAsync(WebAppFixture fixture)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "DELETE FROM honua.raster_data WHERE layer_id = @layerId;";
            delete.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
            await delete.ExecuteNonQueryAsync();
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            WITH base AS (
                SELECT ST_AddBand(
                    ST_MakeEmptyRaster(@size, @size, @xmin, @ymax, @cellx, -@celly, 0, 0, 4326),
                    '8BUI'::text, 1, 0) AS rast
            ), banded AS (
                SELECT ST_AddBand(ST_AddBand(
                    ST_MapAlgebra(rast, 1, '8BUI', '1 + (([rast.x] * 3 + [rast.y] * 5) % 250)', 0),
                    ST_MapAlgebra(rast, 1, '8BUI', '1 + (([rast.x] * 7 + [rast.y]) % 250)', 0)),
                    ST_MapAlgebra(rast, 1, '8BUI', '1 + (([rast.x] + [rast.y] * 11) % 250)', 0)) AS rast
                FROM base
            )
            SELECT COUNT(honua.insert_raster_data(
                @layerId,
                'issue-5437-u8',
                ST_SetValue(ST_SetValue(ST_SetValue(rast, 1, @nodataX, @nodataY, 0), 2, @nodataX, @nodataY, 0), 3, @nodataX, @nodataY, 0),
                NULL,
                now(),
                FALSE,
                now()))
            FROM banded;
            """;
        insert.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        insert.Parameters.AddWithValue("size", Size);
        insert.Parameters.AddWithValue("xmin", XMin);
        insert.Parameters.AddWithValue("ymax", YMax);
        insert.Parameters.AddWithValue("cellx", CellX);
        insert.Parameters.AddWithValue("celly", CellY);
        insert.Parameters.AddWithValue("nodataX", NoDataColumn + 1);
        insert.Parameters.AddWithValue("nodataY", NoDataRow + 1);
        Convert.ToInt64(await insert.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);
    }

    private static async Task<JsonDocument> SetPartialNoDataAndReadSamplesAsync(Npgsql.NpgsqlConnection connection)
    {
        await using var update = connection.CreateCommand();
        update.CommandText = RasterBlockStorage.ReplaceRasterSql("ST_SetValue(rd.raster, 2, @x, @y, 7)", "rd.layer_id = @layerId", "honua");
        update.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        update.Parameters.AddWithValue("x", NoDataColumn + 1);
        update.Parameters.AddWithValue("y", NoDataRow + 1);
        Convert.ToInt64(await update.ExecuteScalarAsync(), CultureInfo.InvariantCulture).Should().Be(1);

        await using var readback = connection.CreateCommand();
        readback.CommandText = $"""
            WITH src AS (
                SELECT {RasterBlockStorage.AssembleRasterSql("rd", "honua")} AS raster, rd.band_count
                FROM honua.raster_data rd
                WHERE rd.layer_id = @layerId
            )
            SELECT jsonb_agg(jsonb_build_object('samples', ST_DumpValues(src.raster, band, false),
                'valid', ST_DumpValues(src.raster, band, true)) ORDER BY band)::text
            FROM src CROSS JOIN generate_series(1, src.band_count) band
            """;
        readback.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        return JsonDocument.Parse((string)(await readback.ExecuteScalarAsync())!);
    }
}
