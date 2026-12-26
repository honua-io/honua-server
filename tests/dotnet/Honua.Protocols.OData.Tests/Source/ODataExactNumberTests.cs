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
public sealed class ODataExactNumberTests : IClassFixture<ODataProHost>
{
    private const string ExactValue = "12345678901234567.8901";
    private readonly WebAppFixture _fixture;

    public ODataExactNumberTests(ODataProHost host)
    {
        _fixture = host.Fixture;
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "budget", Type = MetadataV2FieldType.Decimal, Nullable = true });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "parcel_no", Type = MetadataV2FieldType.BigInteger, Nullable = true });
        _fixture.UpdateV2ResourceSchemaField(0, new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.TimestampOffset, Nullable = true });
    }

    [IntegrationTheory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("PUT")]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /odata/Features(LayerId={layerId},ObjectId={objectId})")]
    public async Task Write_DecimalAsAJsonNumber_IsStoredExactly(string method)
    {
        var marker = $"Exact {method}";
        var objectId = method == "POST" ? 0 : await _fixture.InsertFeatureAsync(0, marker);
        var path = method == "POST" ? "/odata/Layers(0)/Features" : $"/odata/Features(0,{objectId})";
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent($$"""{"name":"{{marker}}","budget":{{ExactValue}}}""", Encoding.UTF8, "application/json")
        };

        using var response = await _fixture.Client.SendAsync(request);

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await _fixture.Client.GetStringAsync(ReadPath(marker))).Should().Contain($"\"budget\":{ExactValue}");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_DecimalWrittenAndRead_KeepsEveryDigit()
    {
        var answer = await PostBatchAsync($$"""
            {"requests":[
              {"id":"1","atomicityGroup":"g","method":"POST","url":"Layers(0)/Features","body":{"name":"Exact batch","budget":{{ExactValue}} } },
              {"id":"2","method":"GET","url":"{{ReadPath("Exact batch")}}"}]}
            """);

        using var document = JsonDocument.Parse(answer);
        var read = document.RootElement.GetProperty("responses").EnumerateArray().Single(static item => item.GetProperty("id").GetString() == "2");
        read.GetProperty("body").GetProperty("value")[0].GetProperty("budget").GetRawText().Should().Be(ExactValue);
    }

    [IntegrationTheory]
    [InlineData("9007199254740993")]
    [InlineData("9007199254740993.0")]
    [InlineData("9.007199254740993E15")]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task Write_Int64AsAJsonNumber_IsStoredExactly(string number)
    {
        var marker = $"Exact {number}";

        using var response = await PostAsync("/odata/Layers(0)/Features", $$"""{"name":"{{marker}}","parcel_no":{{number}}}""");

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await _fixture.Client.GetStringAsync(ReadPath(marker))).Should().Contain("\"parcel_no\":9007199254740993");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    public async Task Write_NumberForATimestampWithOffset_IsRefused()
    {
        using var response = await PostAsync("/odata/Layers(0)/Features", """{"name":"Number as time","observed_at":5}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static string ReadPath(string name) => $"/odata/Layers(0)/Features?$filter=name eq '{name}'";

    private async Task<string> PostBatchAsync(string body)
    {
        using var response = await PostAsync("/odata/$batch", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(path, content);
    }
}
