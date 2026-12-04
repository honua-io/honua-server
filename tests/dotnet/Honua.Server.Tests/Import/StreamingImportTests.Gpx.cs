// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public partial class StreamingImportTests
{
    private const string GpxWaypoints = """
        <wpt lat="37.7749" lon="-122.4194"><name>San Francisco</name></wpt>
        <wpt lat="37.8044" lon="-122.2711"><name>Oakland</name></wpt>
        """;

    private const string GpxTrack = """
        <trk><name>Bay Trail</name><trkseg>
            <trkpt lat="37.7749" lon="-122.4194"/><trkpt lat="37.8044" lon="-122.2711"/><trkpt lat="37.8716" lon="-122.2727"/>
        </trkseg></trk>
        """;

    private const string GpxRoute = """
        <rte><name>Ferry</name>
            <rtept lat="37.7955" lon="-122.3937"/><rtept lat="37.7952" lon="-122.2773"/>
        </rte>
        """;

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [InlineData("track", "gpx_track_table", 1, "MULTILINESTRING")]
    [InlineData("route", "gpx_route_table", 1, "MULTILINESTRING")]
    [InlineData("waypoints", "gpx_waypoint_kind_table", 2, "POINT")]
    public async Task Import_GpxFile_StoresEachKindWithItsGeometryType(string kind, string tableName, int expectedRows, string expectedType)
    {
        var body = kind switch { "track" => GpxTrack, "route" => GpxRoute, _ => GpxWaypoints };

        var result = await ImportGpxAsync(tableName, body);

        (await StoredGeometryTypesAsync(result)).Should().Equal(Enumerable.Repeat(expectedType, expectedRows));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Import_GpxTrackReplacingAWaypointTable_IsRefusedAndKeepsTheWaypoints()
    {
        var waypoints = await ImportGpxAsync("gpx_kind_change_table", GpxWaypoints);

        using var content = GpxUpload("gpx_kind_change_table", GpxTrack);
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", content);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain("does not match the dataset").And.Contain("existing table was kept");
        (await StoredGeometryTypesAsync(waypoints)).Should().Equal("POINT", "POINT");
    }

    private async Task<ImportResult> ImportGpxAsync(string tableName, string body)
    {
        using var content = GpxUpload(tableName, body);
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", content);

        var responseContent = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseContent);
        var result = DeserializeImportResult(responseContent);
        result.Success.Should().BeTrue(result.ErrorMessage);
        return result;
    }

    private async Task<List<string>> StoredGeometryTypesAsync(ImportResult result)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT GeometryType(geometry) FROM {QuoteIdentifier(result.Schema!)}.{QuoteIdentifier(result.PhysicalTableName!)} ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var types = new List<string>();
        while (await reader.ReadAsync())
        {
            types.Add(reader.GetString(0));
        }

        return types;
    }

    // One pre-encoded multipart body, so the request owns a single disposable content.
    private static ByteArrayContent GpxUpload(string tableName, string body)
    {
        const string Boundary = "gpx-upload-boundary";
        string[] lines =
        [
            $"--{Boundary}", "Content-Disposition: form-data; name=\"TableName\"", string.Empty, tableName,
            $"--{Boundary}", "Content-Disposition: form-data; name=\"OverwriteExisting\"", string.Empty, "true",
            $"--{Boundary}", $"Content-Disposition: form-data; name=\"File\"; filename=\"{tableName}.gpx\"",
            "Content-Type: application/gpx+xml", string.Empty,
            $"""<?xml version="1.0" encoding="UTF-8"?><gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">{body}</gpx>""",
            $"--{Boundary}--", string.Empty,
        ];
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\r\n", lines)));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={Boundary}");
        return content;
    }
}
