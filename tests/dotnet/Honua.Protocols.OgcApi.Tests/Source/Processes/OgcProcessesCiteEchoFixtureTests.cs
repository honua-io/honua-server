// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Protocols.Ogc.Api.Processes;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Processes;

// Exercises the suite-owned OGC API Processes echo fixture through the real durable
// job submission, job store, worker, status, and result projection path.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.OgcApiProcesses)]
public sealed class OgcProcessesCiteEchoFixtureTests
{
    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Operation(Operations.JobResults)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task CiteStyleClient_TransformGeoJsonInputs_ReachTheCanonicalExecutor()
    {
        var fixture = CreateFixture();
        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            const string features = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"oldName":7}}]}""";
            var href = "data:application/geo+json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(features));
            foreach (var input in new[]
            {
                $$"""{"value":{{features}},"mediaType":"application/geo+json"}""",
                $$"""{"href":"{{href}}","type":"application/geo+json"}"""
            })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "/ogc/processes/processes/transform.attribute-rename/execution");
                request.Headers.Add("Prefer", "respond-async");
                request.Content = new StringContent(
                    $$$$"""{"inputs":{"input":{{{{input}}}},"from":"oldName","to":"newName"},"response":"raw"}""",
                    Encoding.UTF8, "application/json");
                using var submit = await client.SendAsync(request);
                submit.StatusCode.Should().Be(HttpStatusCode.Created);
                var jobId = await ReadJobIdAsync(submit);
                using var terminal = await PollUntilSucceededAsync(client, jobId);
                using var response = await client.GetAsync($"/ogc/processes/jobs/{jobId}/results");
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var attributes = json.RootElement.GetProperty("features")[0].GetProperty("properties");
                attributes.GetProperty("newName").GetInt32().Should().Be(7);
                attributes.TryGetProperty("oldName", out _).Should().BeFalse();
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Operation(Operations.ProcessExecution)]
    [Operation(Operations.JobStatus)]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /ogc/processes/processes/{processId}")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task CiteStyleClient_CatalogBuffer_ExecutesQualifiedInputsAndReadsNegotiatedResults()
    {
        var fixture = CreateFixture();
        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            using var descriptionResponse = await client.GetAsync("/ogc/processes/processes/geometry.buffer");
            descriptionResponse.EnsureSuccessStatusCode();
            using var description = JsonDocument.Parse(await descriptionResponse.Content.ReadAsStringAsync());
            description.RootElement.GetProperty("inputs").GetProperty("geodesic")
                .GetProperty("minOccurs").GetInt32().Should().Be(0);
            description.RootElement.GetProperty("outputTransmission")[0].GetString().Should().Be("value");

            foreach (var mode in new[] { "document", "raw" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "/ogc/processes/processes/geometry.buffer/execution");
                request.Headers.Add("Prefer", "respond-async");
                request.Content = new StringContent(
                    $$"""
                    {
                      "inputs": {
                        "wkb": { "value": "AQEAAAAAAAAAAAAAAAAAAAAAAAAA", "mediaType": "application/wkb" },
                        "srid": { "value": 4326 },
                        "distance": { "value": 0.1 }
                      },
                      "outputs": { "outputFeatureLayer": { "transmissionMode": "value" } },
                      "response": "{{mode}}"
                    }
                    """, Encoding.UTF8, "application/json");
                using var submit = await client.SendAsync(request);
                submit.StatusCode.Should().Be(HttpStatusCode.Created);
                submit.Headers.Location.Should().NotBeNull();
                var jobId = await ReadJobIdAsync(submit);
                using var terminal = await PollUntilSucceededAsync(client, jobId);
                using var resultResponse = await client.GetAsync($"/ogc/processes/jobs/{jobId}/results");
                resultResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                using var result = JsonDocument.Parse(await resultResponse.Content.ReadAsStringAsync());
                var value = mode == "raw"
                    ? result.RootElement
                    : result.RootElement.GetProperty("outputFeatureLayer").GetProperty("value");
                value.GetProperty("type").GetString().Should().Be("Feature");
                value.GetProperty("geometry").GetProperty("type")
                    .GetString().Should().Be("Polygon");
                value.GetProperty("geometry").GetProperty("coordinates")[0].GetArrayLength()
                    .Should().BeGreaterThan(4);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Operation(Operations.ProcessExecution)]
    [Operation(Operations.JobStatus)]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /ogc/processes/processes/{processId}")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task CiteProfile_EchoFixture_UsesCanonicalDurableRuntimeAndReturnsDeterministicValues()
    {
        var fixture = CreateFixture();
        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            using var canonicalFixtureRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/ogc/processes/processes/honua-geoprocessing/execution");
            canonicalFixtureRequest.Headers.Add("Prefer", "respond-async");
            canonicalFixtureRequest.Content = new StringContent(
                """
                {
                  "inputs": {
                    "plan": {
                      "planId": "protocol-only-fixture",
                      "steps": [{
                        "stepId": "echo",
                        "kind": "geoprocess",
                        "processId": "HONUA-CITE-ECHO",
                        "inputs": { "literal": "teststring" }
                      }]
                    }
                  }
                }
                """,
                Encoding.UTF8,
                "application/json");
            using var canonicalFixtureResponse = await client.SendAsync(canonicalFixtureRequest);
            canonicalFixtureResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var canonicalFixtureError = JsonDocument.Parse(
                await canonicalFixtureResponse.Content.ReadAsStringAsync());
            canonicalFixtureError.RootElement.GetProperty("detail").GetString()
                .Should().Contain("protocol-only process");

            using var descriptionResponse = await client.GetAsync(
                "/ogc/processes/processes/honua-cite-echo");
            descriptionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var description = JsonDocument.Parse(
                await descriptionResponse.Content.ReadAsStringAsync());
            var inputs = description.RootElement.GetProperty("inputs");
            inputs.GetProperty("literal").GetProperty("schema").GetProperty("type")
                .GetString().Should().Be("string");
            inputs.GetProperty("object").GetProperty("schema").GetProperty("properties")
                .TryGetProperty("value", out _).Should().BeTrue();
            var binaryAlternatives = inputs.GetProperty("binary").GetProperty("schema")
                .GetProperty("oneOf");
            binaryAlternatives.GetArrayLength().Should().Be(3);
            binaryAlternatives[0].GetProperty("format").GetString().Should().Be("byte");
            binaryAlternatives[1].GetProperty("required")[0].GetString().Should().Be("value");
            binaryAlternatives[1].GetProperty("not").GetProperty("required")[0]
                .GetString().Should().Be("href");
            binaryAlternatives[1].GetProperty("properties").GetProperty("value")
                .GetProperty("type").GetString().Should().Be("string");
            binaryAlternatives[1].GetProperty("properties").GetProperty("value")
                .TryGetProperty("contentEncoding", out _).Should().BeFalse(
                    "the pinned ETS generates an ordinary string for inline descriptor values");
            binaryAlternatives[2].GetProperty("required")[0].GetString().Should().Be("href");
            binaryAlternatives[2].GetProperty("not").GetProperty("required")[0]
                .GetString().Should().Be("value");
            binaryAlternatives[2].GetProperty("properties").GetProperty("href")
                .GetProperty("pattern").GetString()
                .Should().Be(OgcProcessesCiteEchoFixture.HttpUrlPattern);
            var inlineBinaryFormat = binaryAlternatives[1].GetProperty("properties")
                .GetProperty("format").GetProperty("properties");
            inlineBinaryFormat.GetProperty("mediaType").GetProperty("enum")[0]
                .GetString().Should().Be("image/tiff");
            inlineBinaryFormat.GetProperty("encoding").GetProperty("enum")[0]
                .GetString().Should().Be("base64");
            inputs.GetProperty("mixed").GetProperty("schema").GetProperty("oneOf")
                .GetArrayLength().Should().Be(2);
            inputs.GetProperty("array").GetProperty("schema").GetProperty("oneOf")[1]
                .GetProperty("items")
                .GetProperty("type").GetString().Should().Be("string");
            var bboxInputSchema = inputs.GetProperty("bbox").GetProperty("schema");
            bboxInputSchema.GetProperty("required")[0].GetString().Should().Be("bbox");
            var bboxCoordinateSchemas = bboxInputSchema.GetProperty("properties")
                .GetProperty("bbox").GetProperty("oneOf");
            bboxCoordinateSchemas.GetArrayLength().Should().Be(2);
            bboxCoordinateSchemas[0].GetProperty("minItems").GetInt32().Should().Be(4);
            bboxCoordinateSchemas[0].GetProperty("maxItems").GetInt32().Should().Be(4);
            bboxCoordinateSchemas[1].GetProperty("minItems").GetInt32().Should().Be(6);
            bboxCoordinateSchemas[1].GetProperty("maxItems").GetInt32().Should().Be(6);
            inputs.GetProperty("pause").GetProperty("schema").GetProperty("type")
                .GetString().Should().Be("integer");
            inputs.GetProperty("pause").GetProperty("schema").GetProperty("minimum")
                .GetDouble().Should().Be(0);
            inputs.GetProperty("pause").GetProperty("schema").GetProperty("maximum")
                .GetDouble().Should().Be(OgcProcessesCiteEchoFixture.MaximumPauseSeconds);
            inputs.GetProperty("literal").GetProperty("minOccurs").GetInt32().Should().Be(1);
            inputs.GetProperty("object").GetProperty("minOccurs").GetInt32().Should().Be(0);
            description.RootElement.GetProperty("outputs").GetProperty("binary")
                .GetProperty("schema").GetProperty("oneOf").GetArrayLength().Should().Be(3);
            var bboxOutputSchema = description.RootElement.GetProperty("outputs")
                .GetProperty("bbox").GetProperty("schema").GetProperty("allOf");
            bboxOutputSchema[0].GetProperty("format").GetString().Should().Be("ogc-bbox");
            bboxOutputSchema[1].GetProperty("properties")
                .TryGetProperty("bbox", out _).Should().BeTrue();

            using var invalidBinary = await PostExecutionAsync(client, """
                {
                  "inputs": {
                    "literal": "teststring",
                    "binary": { "type": "wrong/type_not-a-tiff" }
                  },
                  "outputs": { "literal": { "transmissionMode": "value" } }
                }
                """);
            invalidBinary.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var invalidBinaryError = JsonDocument.Parse(
                await invalidBinary.Content.ReadAsStringAsync());
            invalidBinaryError.RootElement.GetProperty("detail").GetString()
                .Should().Contain("binary");

            using var invalidBinaryString = await PostExecutionAsync(client, """
                {
                  "inputs": {
                    "literal": "teststring",
                    "binary": "not-base64"
                  },
                  "outputs": { "binary": { "transmissionMode": "value" } }
                }
                """);
            invalidBinaryString.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var invalidBinaryStringError = JsonDocument.Parse(
                await invalidBinaryString.Content.ReadAsStringAsync());
            invalidBinaryStringError.RootElement.GetProperty("detail").GetString()
                .Should().Contain("base64");

            using var invertedBoundingBox = await PostExecutionAsync(client, """
                {
                  "inputs": {
                    "literal": "teststring",
                    "bbox": { "bbox": [0, 10, 1, 0] }
                  },
                  "outputs": { "bbox": { "transmissionMode": "value" } }
                }
                """);
            invertedBoundingBox.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var invertedBoundingBoxError = JsonDocument.Parse(
                await invertedBoundingBox.Content.ReadAsStringAsync());
            invertedBoundingBoxError.RootElement.GetProperty("detail").GetString()
                .Should().Contain("lower ordinates");

            using var inlineBinarySubmit = await PostExecutionAsync(client, """
                {
                  "response": "document",
                  "inputs": {
                    "literal": "true",
                    "binary": "dGVzdA==",
                    "mixed": "null"
                  },
                  "outputs": {
                    "literal": { "transmissionMode": "value" },
                    "binary": { "transmissionMode": "value" },
                    "mixed": { "transmissionMode": "value" }
                  }
                }
                """);
            inlineBinarySubmit.StatusCode.Should().Be(HttpStatusCode.Created);
            var inlineBinaryJobId = await ReadJobIdAsync(inlineBinarySubmit);
            using var inlineBinaryTerminal = await PollUntilSucceededAsync(client, inlineBinaryJobId);
            inlineBinaryTerminal.RootElement.GetProperty("status").GetString()
                .Should().Be("successful");
            using var inlineBinaryResultsResponse = await client.GetAsync(
                $"/ogc/processes/jobs/{inlineBinaryJobId}/results");
            inlineBinaryResultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var inlineBinaryResults = JsonDocument.Parse(
                await inlineBinaryResultsResponse.Content.ReadAsStringAsync());
            inlineBinaryResults.RootElement.GetProperty("literal").GetString()
                .Should().Be("true");
            inlineBinaryResults.RootElement.GetProperty("binary").GetString()
                .Should().Be("dGVzdA==");
            inlineBinaryResults.RootElement.GetProperty("mixed").GetString()
                .Should().Be("null");

            using var submit = await PostExecutionAsync(client, """
                {
                  "response": "document",
                  "inputs": {
                    "literal": "teststring",
                    "object": { "value": "teststring" },
                    "binary": { "value": "teststring" },
                    "mixed": { "value": "teststring" },
                    "array": ["test1", "test2", "test3"],
                    "bbox": {
                      "bbox": [51.9, 7.0, 52.0, 7.1],
                      "crs": "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
                    }
                  },
                  "outputs": {
                    "literal": { "transmissionMode": "value" },
                    "object": { "transmissionMode": "value" },
                    "binary": { "transmissionMode": "value" },
                    "mixed": { "transmissionMode": "value" },
                    "array": { "transmissionMode": "value" },
                    "bbox": { "transmissionMode": "value" }
                  }
                }
                """);
            submit.StatusCode.Should().Be(HttpStatusCode.Created);
            var jobId = await ReadJobIdAsync(submit);

            using var terminal = await PollUntilSucceededAsync(client, jobId);
            terminal.RootElement.GetProperty("processID").GetString()
                .Should().Be("honua-cite-echo");

            using var resultResponse = await client.GetAsync(
                $"/ogc/processes/jobs/{jobId}/results");
            resultResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var results = JsonDocument.Parse(await resultResponse.Content.ReadAsStringAsync());
            results.RootElement.GetProperty("literal").GetString().Should().Be("teststring");
            results.RootElement.GetProperty("object").GetProperty("value").GetString()
                .Should().Be("teststring");
            results.RootElement.GetProperty("binary").GetProperty("value").GetString()
                .Should().Be("teststring");
            results.RootElement.GetProperty("mixed").GetProperty("value").GetString()
                .Should().Be("teststring");
            results.RootElement.GetProperty("array").GetArrayLength().Should().Be(3);
            results.RootElement.GetProperty("bbox").GetProperty("bbox").GetArrayLength()
                .Should().Be(4);

            var jobStore = fixture.GetService<IExecutionJobStore>();
            var durableJob = await jobStore.GetAsync(jobId);
            durableJob.Should().NotBeNull();
            durableJob!.Status.Should().Be(ExecutionJobStatus.Succeeded);
            durableJob.Spec.Parameters.GetValueOrDefault("submittedVia")
                .Should().Be("OGC-API-Processes");
            durableJob.Spec.Parameters.GetValueOrDefault("protocolProcessId")
                .Should().Be("honua-cite-echo");
            durableJob.Spec.Parameters.GetValueOrDefault("process.output.0")
                .Should().Be("literal");

            using var pausedSubmit = await PostExecutionAsync(client, """
                {
                  "response": "document",
                  "inputs": { "literal": "teststring", "pause": 2 }
                }
                """);
            pausedSubmit.StatusCode.Should().Be(HttpStatusCode.Created);
            var pausedJobId = await ReadJobIdAsync(pausedSubmit);

            using var earlyResults = await client.GetAsync(
                $"/ogc/processes/jobs/{pausedJobId}/results");
            earlyResults.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var earlyError = JsonDocument.Parse(await earlyResults.Content.ReadAsStringAsync());
            earlyError.RootElement.GetProperty("type").GetString().Should().EndWith("result-not-ready");

            using var pausedTerminal = await PollUntilSucceededAsync(client, pausedJobId);
            pausedTerminal.RootElement.GetProperty("status").GetString().Should().Be("successful");
            using var pausedResultsResponse = await client.GetAsync(
                $"/ogc/processes/jobs/{pausedJobId}/results");
            pausedResultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var pausedResults = JsonDocument.Parse(
                await pausedResultsResponse.Content.ReadAsStringAsync());
            pausedResults.RootElement.EnumerateObject().Select(property => property.Name)
                .Should().Equal("literal");
            pausedResults.RootElement.GetProperty("literal").GetString().Should().Be("teststring");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("GET /ogc/processes/processes")]
    [Endpoint("GET /ogc/processes/processes/{processId}")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task CiteProfile_EchoFixture_ExecutesSynchronouslyWithoutAsyncPreference()
    {
        var fixture = CreateFixture();
        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(45);

            (await ReadJobControlOptionsAsync(client, "/ogc/processes/processes/honua-cite-echo"))
                .Should().Equal("async-execute", "sync-execute");
            using var list = JsonDocument.Parse(await client.GetStringAsync("/ogc/processes/processes"));
            var listed = list.RootElement.GetProperty("processes").EnumerateArray()
                .Single(process => process.GetProperty("id").GetString() == OgcProcessesCiteEchoFixture.ProcessId);
            listed.GetProperty("jobControlOptions").EnumerateArray().Select(option => option.GetString())
                .Should().Equal("async-execute", "sync-execute");

            using var body = new StringContent(
                """{"inputs":{"literal":"teststring"},"outputs":{"literal":{"transmissionMode":"value"}},"response":"raw"}""",
                Encoding.UTF8,
                "application/json");
            using var response = await client.PostAsync("/ogc/processes/processes/honua-cite-echo/execution", body);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Contain("teststring");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Operation(Operations.JobResults)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task CiteProfile_EchoFixture_SyncAndAsyncDocumentResultsShareOneShape()
    {
        const string execution =
            """{"inputs":{"literal":"teststring"},"outputs":{"literal":{"transmissionMode":"value"}},"response":"document"}""";
        var fixture = CreateFixture();
        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(45);

            using var submit = await PostExecutionAsync(client, execution);
            submit.StatusCode.Should().Be(HttpStatusCode.Created);
            var jobId = await ReadJobIdAsync(submit);
            using var terminal = await PollUntilSucceededAsync(client, jobId);
            using var asyncResults = JsonDocument.Parse(await client.GetStringAsync($"/ogc/processes/jobs/{jobId}/results"));

            using var body = new StringContent(execution, Encoding.UTF8, "application/json");
            using var syncResponse = await client.PostAsync("/ogc/processes/processes/honua-cite-echo/execution", body);
            syncResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            using var syncResults = JsonDocument.Parse(await syncResponse.Content.ReadAsStringAsync());

            asyncResults.RootElement.GetProperty("literal").GetString().Should().Be("teststring");
            JsonElement.DeepEquals(syncResults.RootElement, asyncResults.RootElement).Should().BeTrue(
                $"sync results {syncResults.RootElement} must match async results {asyncResults.RootElement}");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("{\"literal\":1}", "literal")]
    [InlineData("{\"literal\":\"ok\",\"object\":\"text\"}", "object")]
    [InlineData("{\"literal\":\"ok\",\"mixed\":42}", "mixed")]
    [InlineData("{\"literal\":\"ok\",\"array\":[\"ok\",1]}", "array")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[1,2,3,4,5]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[1,\"bad\"]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[10,0,0,1]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[0,10,1,0]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[0,0,10,1,1,0]}}", "bbox")]
    [InlineData("{\"literal\":\"ok\",\"pause\":11}", "pause")]
    [InlineData("{\"literal\":\"ok\",\"binary\":{\"href\":\"ftp://example.test/file.tif\"}}", "binary")]
    [InlineData("{\"literal\":\"ok\",\"binary\":{\"value\":\"test\",\"href\":\"https://example.test/file.tif\"}}", "binary")]
    [InlineData("{\"literal\":\"ok\",\"unknown\":true}", "unknown")]
    [InlineData("{}", "literal")]
    public void InputValidation_RejectsValuesOutsidePublishedSchemas(
        string json,
        string expectedInput)
    {
        using var document = JsonDocument.Parse(json);
        var inputs = document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone());

        OgcProcessesCiteEchoFixture.TryValidateInputs(inputs, out var error)
            .Should().BeFalse();
        error.Should().Contain(expectedInput);
    }

    [IntegrationTheory]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[1,2,3,4]}}")]
    [InlineData("{\"literal\":\"ok\",\"bbox\":{\"bbox\":[1,2,3,4,5,6]}}")]
    [InlineData("{\"literal\":\"ok\",\"binary\":\"\"}")]
    public void InputValidation_AcceptsPublishedSchemaValues(string json)
    {
        using var document = JsonDocument.Parse(json);
        var inputs = document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone());

        OgcProcessesCiteEchoFixture.TryValidateInputs(inputs, out var error)
            .Should().BeTrue(error);
    }

    private static WebAppFixture CreateFixture()
        => PostgresJobHost.Create()
            .ConfigureServices(services =>
            {
                var certificationConfiguration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["HONUA_REGISTER_TEST_INFRASTRUCTURE"] = "true",
                        ["OgcProcesses:CertificationProfile"] = "ogcapi-processes10"
                    })
                    .Build();
                services.AddOgcProcesses(certificationConfiguration, "Test");
            });

    private static async Task<HttpResponseMessage> PostExecutionAsync(HttpClient client, string json)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/ogc/processes/processes/honua-cite-echo/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<string?[]> ReadJobControlOptionsAsync(HttpClient client, string path)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync(path));
        return [.. document.RootElement.GetProperty("jobControlOptions").EnumerateArray()
            .Select(option => option.GetString())];
    }

    private static async Task<string> ReadJobIdAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("jobID").GetString()
            ?? throw new InvalidOperationException("Execution response did not contain a jobID.");
    }

    private static async Task<JsonDocument> PollUntilSucceededAsync(HttpClient client, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/ogc/processes/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var status = document.RootElement.GetProperty("status").GetString();
            if (status == "successful")
            {
                return JsonDocument.Parse(body);
            }

            status.Should().NotBe("failed", "the certification fixture is deterministic");
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        throw new TimeoutException($"Timed out waiting for OGC process job '{jobId}'.");
    }
}
