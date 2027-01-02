// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.OData.Client;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.OData;

// OData 4.01 Protocol 11.7.7.1: a service must support absolute URIs, absolute paths and paths
// relative to the batch request for the individual requests of a batch.
[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataBatchOwnAddressTests(ODataProHost host, ITestOutputHelper output)
    : IClassFixture<ODataProHost>, IDisposable
{
    private readonly HttpClient _client = host.Fixture.CreateClient();

    public void Dispose() => _client.Dispose();

    [IntegrationTheory]
    [InlineData("/odata/")]
    [InlineData("{own}odata/")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task MultipartBatch_ReadInEachUrlForm_ReturnsTheFeature(string prefix)
    {
        var body = await PostAsync("batch_read",
        [
            "--batch_read", "Content-Type: application/http", "Content-Transfer-Encoding: binary", string.Empty,
            $"GET {Resolve(prefix)}Features(0,1) HTTP/1.1", "Accept: application/json", string.Empty,
            "--batch_read--", string.Empty
        ]);

        body.Should().Contain("HTTP/1.1 200").And.Contain("\"ObjectId\":1");
    }

    [IntegrationTheory]
    [InlineData("/odata/")]
    [InlineData("{own}odata/")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task MultipartBatch_ChangeSetInEachUrlForm_CreatesTheFeature(string prefix)
    {
        const string feature = """{"LayerId":0,"Attributes":{"name":"Own address city"}}""";
        var body = await PostAsync("batch_write",
        [
            "--batch_write", "Content-Type: multipart/mixed;boundary=changeset_1", string.Empty,
            "--changeset_1", "Content-Type: application/http", "Content-Transfer-Encoding: binary", "Content-ID: 1", string.Empty,
            $"POST {Resolve(prefix)}Features HTTP/1.1", "Content-Type: application/json",
            $"Content-Length: {Encoding.UTF8.GetByteCount(feature)}", string.Empty, feature,
            "--changeset_1--", "--batch_write--", string.Empty
        ]);

        body.Should().Contain("HTTP/1.1 201");
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("\"group\"")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_WriteNamedByTheOwnAddress_IsRun(string atomicityGroup)
    {
        var batch = $$$"""
            {"requests":[{"id":"1","atomicityGroup":{{{atomicityGroup}}},"method":"POST","url":"{{{Resolve("{own}odata/")}}}Features","body":{"LayerId":0,"Attributes":{"name":"Own address city"} } }]}
            """;
        using var content = new StringContent(batch, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync("/odata/$batch", content);

        (await response.Content.ReadAsStringAsync()).Should().Contain("\"status\":201");
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("\"group\"")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_PartWithoutAUrl_IsRefusedAndTheOthersRun(string atomicityGroup)
    {
        var batch = $$$"""
            {"requests":[{"id":"1","atomicityGroup":{{{atomicityGroup}}},"method":"POST","url":null,"body":{"LayerId":0}},{"id":"2","method":"GET","url":"/odata/Features(0,1)"}]}
            """;
        using var content = new StringContent(batch, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        reply.RootElement.GetProperty("responses").EnumerateArray().Select(static part => part.GetProperty("status").GetInt32())
            .Should().Equal(400, 200);
    }

    [IntegrationTheory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\" \"")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task JsonBatch_PartWithoutAUrlAfterAWrite_KeepsTheAnswerOfTheWrite(string missingUrl)
    {
        var batch = $$$"""
            {"requests":[{"id":"1","atomicityGroup":"group","method":"POST","url":"/odata/Features","body":{"LayerId":0,"Attributes":{"name":"Before a missing URL"} } },{"id":"2","method":"GET","url":{{{missingUrl}}} }]}
            """;
        using var content = new StringContent(batch, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        reply.RootElement.GetProperty("responses").EnumerateArray().Select(static part => part.GetProperty("status").GetInt32())
            .Should().Equal(201, 400);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task ExecuteBatch_WithTheDotNetClientDefaults_ReturnsTheLayers()
    {
        using var recorder = new RecordingHandler(_client);
        using var recorded = new HttpClient(recorder) { BaseAddress = _client.BaseAddress };
        var context = ODataTestClient.CreateContext(recorded);

        List<ODataLayer> layers = [];
        var outcome = await Record.ExceptionAsync(async () =>
        {
            var batch = await context.ExecuteBatchAsync(context.CreateQuery<ODataLayer>("Layers"));
            layers = [.. batch.Cast<QueryOperationResponse<ODataLayer>>().Single()];
        });
        output.WriteLine("Read batch request lines: " + string.Join(" | ", recorder.RequestLines));

        outcome.Should().BeNull("the client sent " + string.Join(" | ", recorder.RequestLines));
        layers.Should().NotBeEmpty();
    }

    [IntegrationTheory]
    [InlineData(SaveChangesOptions.BatchWithSingleChangeset | SaveChangesOptions.UseRelativeUri)]
    [InlineData(SaveChangesOptions.BatchWithSingleChangeset)]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task SaveChanges_WithTheDotNetClientInABatch_IsAccepted(SaveChangesOptions options)
    {
        using var recorder = new RecordingHandler(_client);
        using var recorded = new HttpClient(recorder) { BaseAddress = _client.BaseAddress };
        var context = ODataTestClient.CreateContext(recorded);
        context.AddObject("Features", new ODataFeature { LayerId = 0, Attributes = """{"name":"Client batch city"}""" });

        var outcome = await Record.ExceptionAsync(() => context.SaveChangesAsync(options));
        output.WriteLine($"Write batch request lines ({options}): " + string.Join(" | ", recorder.RequestLines));

        outcome.Should().BeNull("the client sent " + string.Join(" | ", recorder.RequestLines));
    }

    private string Resolve(string prefix) => prefix.Replace("{own}", _client.BaseAddress!.AbsoluteUri, StringComparison.Ordinal);

    private async Task<string> PostAsync(string boundary, string[] lines)
    {
        using var content = new StringContent(string.Join("\r\n", lines), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed;boundary={boundary}");
        using var response = await _client.PostAsync("/odata/$batch", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private sealed class RecordingHandler(HttpClient inner) : HttpMessageHandler
    {
        public List<string> RequestLines { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var header in request.Headers)
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Content is not null)
            {
                var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                copy.Content = new ByteArrayContent(bytes);
                foreach (var header in request.Content.Headers)
                {
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                RequestLines.AddRange(Encoding.UTF8.GetString(bytes).Split("\r\n")
                    .Where(static line => line.EndsWith(" HTTP/1.1", StringComparison.Ordinal)));
            }

            return await inner.SendAsync(copy, cancellationToken);
        }
    }
}
