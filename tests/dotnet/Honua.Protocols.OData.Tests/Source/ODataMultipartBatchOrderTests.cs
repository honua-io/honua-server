// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Tests.Features.Protocols.OData;

// A multipart batch is processed in request order and answered part for part, with each change set
// answered by one nested multipart part.
[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataMultipartBatchOrderTests : IAsyncLifetime
{
    private const string Boundary = "batch_read_write_read";
    private const string ChangesetBoundary = "changeset_write";
    private const string ChangedName = "Renamed inside the change set";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task MultipartBatch_ReadWriteRead_RunsInRequestOrderAndNestsTheChangeSet()
    {
        using var response = await PostMultipartAsync([.. GetPart("Features(0,1)"), .. ChangeSetPart("write"), .. GetPart("Features(0,1)")]);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var parts = await ReadPartsAsync(response);
        parts.Select(static part => part.ContentType).Should().Equal("application/http", "multipart/mixed", "application/http");
        parts[0].Body.Should().Contain("HTTP/1.1 200").And.NotContain(ChangedName);
        parts[1].Body.Should().Contain("HTTP/1.1 200").And.Contain("Content-ID: write");
        parts[2].Body.Should().Contain("HTTP/1.1 200").And.Contain(ChangedName);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task MultipartBatch_PartWithoutContentIdAfterAChangeSet_IsAnswered()
    {
        using var response = await PostMultipartAsync([.. ChangeSetPart("2"), .. GetPart("Features(0,1)")]);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var parts = await ReadPartsAsync(response);
        parts.Select(static part => part.ContentType).Should().Equal("multipart/mixed", "application/http");
        parts[1].Body.Should().Contain("HTTP/1.1 200").And.Contain(ChangedName);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_AtomicityGroupSplitByAnotherRequest_IsRefusedBeforeAnyPartRuns()
    {
        var body = $$$"""
            {"requests":[
              {"id":"a1","atomicityGroup":"a","method":"PATCH","url":"Features(LayerId=0,ObjectId=1)","body":{"name":"{{{ChangedName}}}"}},
              {"id":"b","method":"GET","url":"Features(LayerId=0,ObjectId=1)"},
              {"id":"a2","atomicityGroup":"a","method":"GET","url":"Features(LayerId=0,ObjectId=1)"}]}
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.PostAsync("/odata/$batch", content);

        var answer = await response.Content.ReadAsStringAsync();
        using var document = System.Text.Json.JsonDocument.Parse(answer);
        var statuses = document.RootElement.GetProperty("responses").EnumerateArray()
            .ToDictionary(static item => item.GetProperty("id").GetString()!, static item => item.GetProperty("status").GetInt32());
        statuses.Should().Equal(new Dictionary<string, int> { ["a1"] = 400, ["b"] = 200, ["a2"] = 400 });
        answer.Should().NotContain(ChangedName);
    }

    private async Task<HttpResponseMessage> PostMultipartAsync(string[] parts)
    {
        var payload = string.Join("\r\n", [.. parts, $"--{Boundary}--", string.Empty]);
        using var content = new StringContent(payload, Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse($"multipart/mixed;boundary={Boundary}");
        return await _fixture.Client.PostAsync("/odata/$batch", content);
    }

    private static string[] ChangeSetPart(string contentId) =>
    [
        $"--{Boundary}",
        $"Content-Type: multipart/mixed;boundary={ChangesetBoundary}",
        string.Empty,
        $"--{ChangesetBoundary}",
        "Content-Type: application/http",
        "Content-Transfer-Encoding: binary",
        $"Content-ID: {contentId}",
        string.Empty,
        "PATCH /odata/Features(LayerId=0,ObjectId=1) HTTP/1.1",
        "Content-Type: application/json",
        string.Empty,
        $$"""{"name":"{{ChangedName}}"}""",
        $"--{ChangesetBoundary}--",
    ];

    private static string[] GetPart(string path) =>
    [
        $"--{Boundary}",
        "Content-Type: application/http",
        "Content-Transfer-Encoding: binary",
        string.Empty,
        $"GET /odata/{path} HTTP/1.1",
        "Accept: application/json",
        string.Empty,
    ];

    private static async Task<List<(string ContentType, string Body)>> ReadPartsAsync(HttpResponseMessage response)
    {
        var boundary = HeaderUtilities.RemoveQuotes(
            Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(response.Content.Headers.ContentType!.ToString()).Boundary).Value!;
        var reader = new MultipartReader(boundary, await response.Content.ReadAsStreamAsync());
        var parts = new List<(string ContentType, string Body)>();
        while (await reader.ReadNextSectionAsync() is { } section)
        {
            using var bodyReader = new StreamReader(section.Body);
            var mediaType = section.ContentType!.Split(';')[0].Trim();
            parts.Add((mediaType, await bodyReader.ReadToEndAsync()));
        }

        return parts;
    }
}
