// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed partial class ImportUploadRejectionTests
{
    private const string UploadRoute = "/api/v1/admin/import/upload";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_BareShapefile_ReturnsTheShapefileMessage()
    {
        using var upload = Upload("parcels.shp", [1, 2, 3, 4]);
        using var response = await PostAsync(new WebAppFixture(), upload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("must be a .zip containing .shp and .dbf");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_NonIntegerSourceSrid_ReturnsTheSridMessage()
    {
        using var upload = Upload("points.geojson", GeoJson(1), ("SourceSrid", "EPSG:2227"));

        using var response = await PostAsync(new WebAppFixture(), upload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("coordinate-system code must be an integer");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_LargerThanMemoryAndBackgroundLimits_IsQueuedAsABackgroundJob()
    {
        var fixture = WithImportLimits(new ImportLimits { MaxMemoryBytes = 1024, BackgroundJobThresholdBytes = 512 });

        using var upload = Upload("points.geojson", GeoJson(100));
        using var response = await PostAsync(fixture, upload);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        body.Should().Contain("jobId");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_InMemoryFormatOverItsLimit_IsRefusedWith413BeforeAnyJob()
    {
        var fixture = WithImportLimits(new ImportLimits { MaxMemoryBytes = 16 });

        using var upload = Upload("geometries.wkb", Enumerable.Repeat((byte)1, 64).ToArray());
        using var response = await PostAsync(fixture, upload);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync()).Should().Contain("parsed whole in memory");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/preview")]
    public async Task Preview_InMemoryFormatOverItsLimit_IsRefusedWith413BeforeParsing()
    {
        var fixture = WithImportLimits(new ImportLimits { MaxMemoryBytes = 16 });

        using var upload = Upload("geometries.wkb", Enumerable.Repeat((byte)1, 64).ToArray());
        using var response = await SendAsync(fixture, "/api/v1/admin/import/preview", upload);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync()).Should().Contain("parsed whole in memory");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_AboveTheDefaultInRequestThreshold_IsQueuedInsteadOfImportedInline()
    {
        var geoJson = GeoJson(130_000);
        ((long)geoJson.Length).Should().BeGreaterThan(new ImportLimits().BackgroundJobThresholdBytes);

        using var upload = Upload("points.geojson", geoJson);
        using var response = await PostAsync(new WebAppFixture(), upload);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        body.Should().Contain("jobId");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_EmptyMultipartBody_ReturnsBadRequestNotServerError()
    {
        using var body = new ByteArrayContent([]);
        body.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=X");

        using var response = await SendAsync(new WebAppFixture(), UploadRoute, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not complete multipart form data");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_BoundaryLongerThanTheMultipartLimit_ReturnsBadRequestNotServerError()
    {
        using var body = new ByteArrayContent([]);
        body.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={new string('b', 5000)}");

        using var response = await SendAsync(new WebAppFixture(), UploadRoute, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("valid boundary");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/preview")]
    public async Task Preview_JsonContentType_ReturnsUnsupportedMediaType()
    {
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await SendAsync(new WebAppFixture(), "/api/v1/admin/import/preview", body);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [InlineData("select", "reserved SQL word")]
    [InlineData("bu_café", "ASCII letters")]
    public async Task Upload_TableNameTheImporterRefuses_ReturnsTheReasonAsBadRequest(string tableName, string expectedReason)
    {
        using var upload = Upload("points.geojson", GeoJson(1), ("TableName", tableName));

        using var response = await PostAsync(new WebAppFixture(), upload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(expectedReason);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_GeoJsonNamedAsGeoPackage_ReportsThatTheFileIsNotAGeoPackage()
    {
        using var upload = Upload("points.gpkg", GeoJson(1));
        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain("not a GeoPackage");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_UnknownDatumTransformation_ReportsTheUnsupportedCode()
    {
        using var upload = Upload("points.geojson", GeoJson(1), ("DatumTransformationWkid", "123456789"));

        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain("datumTransformation WKID 123456789 is not supported");
    }

    private static WebAppFixture WithImportLimits(ImportLimits limits)
        => new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<ImportLimits>();
            services.AddSingleton(limits);
        });

    private static Task<HttpResponseMessage> PostAsync(WebAppFixture fixture, HttpContent upload)
        => SendAsync(fixture, UploadRoute, upload);

    private static async Task<HttpResponseMessage> SendAsync(WebAppFixture fixture, string route, HttpContent content)
    {
        try
        {
            await fixture.InitializeAsync();
            using var client = fixture.CreateClient();
            return await client.PostAsync(route, content);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // One pre-encoded multipart body, so the request owns a single disposable content.
    private static ByteArrayContent Upload(string fileName, byte[] bytes, params (string Name, string Value)[] fields)
    {
        const string Boundary = "upload-rejection-boundary";
        (string Name, string Value)[] allFields = fields.Any(field => field.Name == "TableName")
            ? fields
            : [("TableName", $"upload_limits_{Guid.NewGuid():N}"[..28]), .. fields];
        var head = new StringBuilder();
        foreach (var (name, value) in allFields)
        {
            head.Append(CultureInfo.InvariantCulture, $"--{Boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n");
        }

        head.Append(CultureInfo.InvariantCulture, $"--{Boundary}\r\nContent-Disposition: form-data; name=\"File\"; filename=\"{fileName}\"\r\nContent-Type: application/octet-stream\r\n\r\n");
        var content = new ByteArrayContent([.. Encoding.UTF8.GetBytes(head.ToString()), .. bytes, .. Encoding.UTF8.GetBytes($"\r\n--{Boundary}--\r\n")]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={Boundary}");
        return content;
    }

    private static byte[] GeoJson(int featureCount)
    {
        var features = string.Join(",", Enumerable.Range(1, featureCount).Select(index =>
            $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.{{{index}}},37.7]},"properties":{"n":{{{index}}}}}"""));
        return Encoding.UTF8.GetBytes($$"""{"type":"FeatureCollection","features":[{{features}}]}""");
    }
}
