// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.OData;

// JSON 19.1 and Protocol 11.7.7.2: a later request may address the entity that an earlier one created or returned.
[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataBatchReferenceTests(ODataProHost host) : IClassFixture<ODataProHost>
{
    private const string Renamed = "Renamed by reference";

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public Task JsonBatch_PatchOfTheEntityAnEarlierReadReturned_IsPerformed()
        => AssertRenamedByReferenceAsync(JsonBatch);

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public Task MultipartBatch_PatchOfTheEntityAnEarlierReadReturned_IsPerformed()
        => AssertRenamedByReferenceAsync(MultipartBatch);

    private async Task AssertRenamedByReferenceAsync(Func<long, StringContent> createBatch)
    {
        var objectId = await host.Fixture.InsertFeatureAsync(0, "Before reference");
        using var content = createBatch(objectId);

        using var response = await host.Fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Fixture.Client.GetStringAsync($"/odata/Features(0,{objectId})"))
            .Should().Contain(Renamed, await response.Content.ReadAsStringAsync());
    }

    private static StringContent JsonBatch(long objectId)
        => new($$"""
            {"requests":[
              {"id":"1","method":"GET","url":"/odata/Features(0,{{objectId}})"},
              {"id":"2","dependsOn":["1"],"method":"PATCH","url":"$1","body":{"name":"{{Renamed}}"} }]}
            """, Encoding.UTF8, "application/json");

    private static StringContent MultipartBatch(long objectId)
    {
        const string body = $$"""{"name":"{{Renamed}}"}""";
        string[] lines =
        [
            "--batch", "Content-Type: application/http", "Content-Transfer-Encoding: binary", "Content-ID: 1", string.Empty,
            $"GET /odata/Features(0,{objectId}) HTTP/1.1", string.Empty, string.Empty,
            "--batch", "Content-Type: application/http", "Content-Transfer-Encoding: binary", "Content-ID: 2", string.Empty,
            "PATCH $1 HTTP/1.1", "Content-Type: application/json", $"Content-Length: {body.Length}", string.Empty, body,
            "--batch--", string.Empty
        ];
        var content = new StringContent(string.Join("\r\n", lines), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/mixed;boundary=batch");
        return content;
    }
}
