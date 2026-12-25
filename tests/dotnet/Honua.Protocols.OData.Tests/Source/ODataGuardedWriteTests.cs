// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataGuardedWriteTests : IClassFixture<ODataProHost>
{
    private const string StaleETag = "\\\"0000000000000000\\\"";
    private readonly WebAppFixture _fixture;

    public ODataGuardedWriteTests(ODataProHost host)
    {
        _fixture = host.Fixture;
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false });
    }

    public static TheoryData<string, string> StaleBodies => new()
    {
        { "PUT", "@odata.etag" },
        { "PATCH", "@odata.etag" },
        { "PATCH", "@etag" },
    };

    [IntegrationTheory]
    [MemberData(nameof(StaleBodies))]
    [Operation(Operations.Update)]
    [Endpoint("PUT /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task Write_WithAStaleETagInAV401Body_IsNotPerformed(string method, string annotation)
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Kept");

        using var response = await SendAsync(method, objectId, ("4.01", $$"""{"{{annotation}}":"{{StaleETag}}","name":"Lost update"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await ReadNameAsync(objectId)).Should().Be("Kept");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task Write_WithAnETagInAV40Body_IgnoresIt()
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Before");

        using var response = await SendAsync("PUT", objectId, ("4.0", $$"""{"@odata.etag":"{{StaleETag}}","name":"After"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadNameAsync(objectId)).Should().Be("After");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task Write_WithTheCurrentETagInTheBody_IsPerformed()
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Before");
        var etag = (await ReadFeatureAsync(objectId)).GetProperty("@odata.etag").GetRawText();

        using var response = await SendAsync("PUT", objectId, ("4.01", $$"""{"@odata.etag":{{etag}},"name":"After"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadNameAsync(objectId)).Should().Be("After");
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("\"group\"")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task BatchWrite_WithAStaleETagInAV401Body_IsNotPerformed(string atomicityGroup)
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Kept");

        var answer = await PostJsonBatchAsync(
            $$"""{"id":"1","atomicityGroup":{{atomicityGroup}},"method":"PATCH","url":"Features(0,{{objectId}})","body":{"@odata.etag":"{{StaleETag}}","name":"Lost update"} }""");

        answer.Should().Contain("\"status\":412");
        (await ReadNameAsync(objectId)).Should().Be("Kept");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task Replace_WithoutARequiredField_IsRefusedAndNamesIt()
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Kept");

        using var response = await SendAsync("PUT", objectId, ("4.01", """{"population":5}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("name");
        (await ReadNameAsync(objectId)).Should().Be("Kept");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task ChangeSetReplace_WithoutARequiredField_IsRefused()
    {
        var objectId = await _fixture.InsertFeatureAsync(0, "Kept");

        var answer = await PostJsonBatchAsync(
            $$"""{"id":"1","atomicityGroup":"group","method":"PUT","url":"Features(0,{{objectId}})","body":{"population":5} }""");

        answer.Should().Contain("\"status\":400").And.Contain("name");
        (await ReadNameAsync(objectId)).Should().Be("Kept");
    }

    private async Task<HttpResponseMessage> SendAsync(string method, long objectId, (string Version, string Body) content)
    {
        var (version, body) = content;
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/odata/Features(LayerId=0,ObjectId={objectId})")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("OData-Version", version);
        return await _fixture.Client.SendAsync(request);
    }

    private async Task<string> PostJsonBatchAsync(string requests)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/odata/$batch")
        {
            Content = new StringContent($$"""{"requests":[{{requests}}]}""", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("OData-Version", "4.01");
        using var response = await _fixture.Client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string?> ReadNameAsync(long objectId)
        => ODataTestHelpers.ParseAttributes(await ReadFeatureAsync(objectId)).GetProperty("name").GetString();

    private async Task<JsonElement> ReadFeatureAsync(long objectId)
    {
        using var document = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"/odata/Features(0,{objectId})"));
        return document.RootElement.Clone();
    }
}
