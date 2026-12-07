// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Import.UploadRequestTestHost;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class UploadRequestHandlingTests : IAsyncLifetime
{
    private WebAppFixture _fixture = null!;

    public async Task InitializeAsync() => _fixture = await StartAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static readonly Dictionary<string, (HttpStatusCode Status, string Detail)> _transportFailures = new()
    {
        ["refused"] = (HttpStatusCode.BadGateway, "The source could not be reached."),
        ["tls"] = (HttpStatusCode.BadGateway, "A secure connection to the source could not be established."),
        ["midfail"] = (HttpStatusCode.BadGateway, "The source closed the connection before the file was complete."),
        ["timeout"] = (HttpStatusCode.GatewayTimeout, "The source did not respond in time."),
    };

    [IntegrationTheory]
    [InlineData(UploadUrl, "refused")]
    [InlineData(PreviewUrl, "refused")]
    [InlineData(UploadUrl, "tls")]
    [InlineData(PreviewUrl, "tls")]
    [InlineData(UploadUrl, "midfail")]
    [InlineData(PreviewUrl, "midfail")]
    [InlineData(UploadUrl, "timeout")]
    [InlineData(PreviewUrl, "timeout")]
    [Endpoint("POST /api/v1/admin/import/upload-url")]
    [Endpoint("POST /api/v1/admin/import/preview-url")]
    public async Task RemoteImport_SourceFailsInTransport_ReturnsGatewayProblemNamingTheFailure(string route, string failure)
    {
        var expected = _transportFailures[failure];
        var sourceUrl = $"https://s3.amazonaws.com/sample-bucket/{failure}.geojson";
        var json = route == PreviewUrl
            ? $$"""{"sourceUrl":"{{sourceUrl}}"}"""
            : $$"""{"sourceUrl":"{{sourceUrl}}","tableName":"src_{{failure}}"}""";

        using var response = await new ImportClient(_fixture.Client).PostAsync(route, new StringContent(json, Encoding.UTF8, "application/json"));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected.Status, body);
        ProblemDetail(body).Should().Be(expected.Detail);
        body.Should().NotContain("10.1.2.3").And.NotContain("prematurely");
    }

    [IntegrationTheory]
    [InlineData("MZ_code,lon,lat\nA,-157.8,21.3\n")]
    [InlineData("Dim ension,lon,lat\nA,-157.8,21.3\n")]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_CsvWhoseFirstFieldLooksLikeASignature_IsImported(string csv)
    {
        var table = $"sig_{Guid.NewGuid():N}"[..20];

        using var response = await new ImportClient(_fixture.Client).PostAsync(Upload, Form("data.csv", csv, ("TableName", table), ("SourceSrid", "4326"), ("Encoding", "utf-8")));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var result = JsonDocument.Parse(body);
        result.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
        result.RootElement.GetProperty("featureCount").GetInt32().Should().Be(1, body);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_CsvWithNamedCoordinateColumns_ImportsPointsWithoutAGeometryWarning()
    {
        var warnings = await UploadCoordinateCsvAsync(("LongitudeColumn", "EAST_DEG"), ("LatitudeColumn", "NORTH_DEG"));

        warnings.Should().NotContain(warning => warning.Contains("No geometry column", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_CsvWithUnrecognisedCoordinateColumns_WarnsThatNoGeometryWasMapped()
    {
        var warnings = await UploadCoordinateCsvAsync();

        warnings.Should().Contain(warning => warning.Contains("No geometry column", StringComparison.Ordinal));
    }

    private async Task<List<string>> UploadCoordinateCsvAsync(params (string, string)[] coordinateFields)
    {
        const string csv = "site,EAST_DEG,NORTH_DEG\nA,-157.8,21.3\n";
        (string, string)[] fields = [("TableName", $"xy_{Guid.NewGuid():N}"[..20]), .. coordinateFields];

        using var response = await new ImportClient(_fixture.Client).PostAsync(Upload, Form("sites.csv", csv, fields));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var result = JsonDocument.Parse(body);
        result.RootElement.GetProperty("featureCount").GetInt32().Should().Be(1, body);
        return result.RootElement.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString() ?? string.Empty).ToList();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    public async Task TilePackage_RawBodyAboveTheEditCeiling_ReachesTheHandler()
    {
        using var content = new ByteArrayContent(new byte[26 * 1024 * 1024]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await new ImportClient(_fixture.Client).PostAsync(TilePackage + "?tilesetId=raw_ceiling&fileName=a.tpkx&dryRun=true", content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("not a valid tile-cache package");
    }

    [IntegrationTheory]
    [InlineData("LoadMode", "Upsert")]
    [InlineData("OverwriteExisting", "true")]
    [InlineData("ForceBackground", "on")]
    [InlineData("Overwrite", "true")]
    [InlineData("TableName", "second_table")]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_OptionNotUnderstood_IsRefusedNamingTheField(string field, string value)
    {
        var table = $"opt_{Guid.NewGuid():N}"[..20];

        using var response = await new ImportClient(_fixture.Client).PostAsync(Upload, Form("data.geojson", GeoJson(1), ("TableName", table), (field, value)));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        ProblemDetail(body).Should().Contain($"'{field}'");
    }

    [IntegrationTheory]
    [InlineData(UploadUrl, """{"sourceUrl":"https://s3.amazonaws.com/sample-bucket/ok.geojson","tableName":"json_opt","overwrite":true}""", "overwrite")]
    [InlineData(UploadUrl, """{"sourceUrl":"https://s3.amazonaws.com/sample-bucket/ok.geojson","tableName":"json_opt","OverwriteExisting":true}""", "OverwriteExisting")]
    [InlineData(UploadUrl, """{"sourceUrl":"https://s3.amazonaws.com/sample-bucket/ok.geojson","tableName":"json_opt","loadMode":"Upsert"}""", "loadMode")]
    [InlineData(PreviewUrl, """{"sourceUrl":"https://s3.amazonaws.com/sample-bucket/ok.geojson","sheet":"1"}""", "sheet")]
    [InlineData(UploadObject, """{"connectionId":"6f1f7e86-6a7b-4bb0-8f0e-3cb7d4c4f001","key":"a.geojson","tableName":"json_opt","replace":true}""", "replace")]
    [Endpoint("POST /api/v1/admin/import/upload-url")]
    [Endpoint("POST /api/v1/admin/import/preview-url")]
    [Endpoint("POST /api/v1/admin/import/upload-object")]
    public async Task JsonImport_PropertyNotUnderstood_IsRefusedNamingTheField(string route, string json, string namedField)
    {
        using var response = await new ImportClient(_fixture.Client).PostAsync(route, new StringContent(json, Encoding.UTF8, "application/json"));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        ProblemDetail(body).Should().Contain($"'{namedField}'");
    }

    [IntegrationTheory]
    [InlineData("format", "CloudOptimizedGeoTiff")]
    [InlineData("srid", "EPSG:4326")]
    [InlineData("name", "second_name")]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task Raster_OptionNotUnderstood_IsRefusedNamingTheField(string field, string value)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(RasterImportEndpointTests.CreateMinimalGeoTiffBytes());
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "file", FileName = "options.tif" };
        using var layerId = new StringContent("1");
        using var name = new StringContent("raster_options");
        using var option = new StringContent(value);
        form.Add(file);
        form.Add(layerId, "layerId");
        form.Add(name, "name");
        form.Add(option, field);

        using var response = await new ImportClient(_fixture.Client).PostAsync(Raster, form);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        ProblemDetail(body).Should().Contain($"'{field}'");
    }
}
