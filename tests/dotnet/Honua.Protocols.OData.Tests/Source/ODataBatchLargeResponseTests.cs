// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataBatchLargeResponseTests : IAsyncLifetime
{
    private const int OneMegabyte = 1024 * 1024;
    private const int SeededRowCount = 1005;
    private const int DefaultPageSize = 1000;
    private const int NotesLength = 1200;

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
        await SeedLargeFeaturesAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_WithLargeStreamingGet_ReturnsCompleteAnswerOverOneMegabyte()
    {
        const string batchRequest = """
            {
              "requests": [
                {
                  "id": "stream-1",
                  "method": "GET",
                  "url": "Layers(0)/Features?$top=1500"
                }
              ]
            }
            """;

        using var content = new StringContent(batchRequest, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/odata/$batch", content);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        Encoding.UTF8.GetByteCount(raw).Should().BeGreaterThan(OneMegabyte);

        using var doc = JsonDocument.Parse(raw);
        var item = doc.RootElement.GetProperty("responses").EnumerateArray().Single();
        item.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status200OK);
        var body = item.GetProperty("body");
        body.GetProperty("value").GetArrayLength().Should().Be(DefaultPageSize);
        body.GetProperty("@odata.nextLink").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_WithLargeNonStreamingGets_ReturnsAnswerOverOneMegabyte()
    {
        const string batchRequest = """
            {
              "requests": [
                { "id": "page-1", "method": "GET", "url": "Layers(0)/Features?$top=500" },
                { "id": "page-2", "method": "GET", "url": "Layers(0)/Features?$top=500&$skip=500" }
              ]
            }
            """;

        using var content = new StringContent(batchRequest, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/odata/$batch", content);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        Encoding.UTF8.GetByteCount(raw).Should().BeGreaterThan(OneMegabyte);

        using var doc = JsonDocument.Parse(raw);
        var responses = doc.RootElement.GetProperty("responses").EnumerateArray().ToArray();
        responses.Should().HaveCount(2);
        responses[0].GetProperty("status").GetInt32().Should().Be(StatusCodes.Status200OK);
        responses[0].GetProperty("body").GetProperty("value").GetArrayLength().Should().Be(500);
        responses[1].GetProperty("status").GetInt32().Should().Be(StatusCodes.Status200OK);
        responses[1].GetProperty("body").GetProperty("value").GetArrayLength().Should().Be(500);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task MultipartBatch_WithLargeStreamingGet_ReturnsCompleteAnswerOverOneMegabyte()
    {
        const string boundary = "batch_large_stream";
        var payload = string.Join("\r\n",
        [
            $"--{boundary}",
            "Content-Type: application/http",
            "Content-Transfer-Encoding: binary",
            string.Empty,
            "GET /odata/Layers(0)/Features?$top=1500 HTTP/1.1",
            "Accept: application/json",
            string.Empty,
            $"--{boundary}--",
            string.Empty
        ]);

        using var content = new StringContent(payload, Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed;boundary={boundary}");
        using var response = await _fixture.Client.PostAsync("/odata/$batch", content);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Encoding.UTF8.GetByteCount(raw).Should().BeGreaterThan(OneMegabyte);
        raw.Should().Contain("HTTP/1.1 200 OK");
        raw.Should().Contain("\"@odata.nextLink\"");
    }

    private async Task SeedLargeFeaturesAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM features WHERE layer_id = 0;
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT
                0,
                ST_SetSRID(ST_MakePoint(-122.4 + (gs * 0.0001), 37.7 + (gs * 0.0001)), 4326),
                jsonb_build_object(
                    'name', 'City ' || gs,
                    'population', gs,
                    'notes', repeat('x', @notesLength))
            FROM generate_series(1, @rowCount) AS gs;
            """;
        command.Parameters.AddWithValue("notesLength", NotesLength);
        command.Parameters.AddWithValue("rowCount", SeededRowCount);
        await command.ExecuteNonQueryAsync();
    }
}
