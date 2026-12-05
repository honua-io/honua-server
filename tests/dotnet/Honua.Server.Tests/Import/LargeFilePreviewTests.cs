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

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class LargeFilePreviewTests : IAsyncLifetime
{
    private const int FeatureCount = 12_000;
    private const long PreviousPreviewCeilingBytes = 10L * 1024 * 1024;

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/preview")]
    public async Task Preview_FileLargerThanTenMegabytes_ReadsTheHeadAndReportsTheDeclaredCoordinateSystem()
    {
        var geoJson = DeclaredStatePlaneGeoJson();
        geoJson.Length.Should().BeGreaterThan((int)PreviousPreviewCeilingBytes);
        using var content = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(geoJson);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/geo+json");
        content.Add(fileContent, "file", "parcels.geojson");

        using var response = await _fixture.Client.PostAsync("/api/v1/admin/import/preview", content);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var preview = JsonDocument.Parse(body);
        preview.RootElement.GetProperty("detectedSrid").GetInt32().Should().Be(2227);
        preview.RootElement.GetProperty("totalFeatureCount").GetInt32().Should().BeLessThan(FeatureCount,
            "the preview samples the head of the file rather than reading all of it");
    }

    private static byte[] DeclaredStatePlaneGeoJson()
    {
        var padding = new string('x', 1_000);
        var builder = new StringBuilder(FeatureCount * 1_100);
        builder.Append("""{"type":"FeatureCollection","crs":{"type":"name","properties":{"name":"EPSG:2227"}},"features":[""");
        for (var i = 0; i < FeatureCount; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("""{"type":"Feature","geometry":{"type":"Point","coordinates":[6000000,2100000]},"properties":{"parcel":""")
                .Append(i)
                .Append(",\"notes\":\"")
                .Append(padding)
                .Append("\"}}");
        }

        builder.Append("]}");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }
}
