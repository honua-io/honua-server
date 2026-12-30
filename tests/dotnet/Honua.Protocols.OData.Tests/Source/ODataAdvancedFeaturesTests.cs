// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.OData.Models;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataAdvancedFeaturesTests : IClassFixture<ODataProHost>, IAsyncLifetime
{
    private const int TestLayerId = 0;

    private readonly HttpClient _client;
    private WebAppFixture? _mutableFixture;

    public ODataAdvancedFeaturesTests(ODataProHost host) => _client = host.Fixture.Client;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _mutableFixture?.DisposeAsync() ?? Task.CompletedTask;

    // Cases that change data or send writes own a private host and schema.
    private async Task<WebAppFixture> StartMutableFixtureAsync()
        => _mutableFixture = await ODataProHost.StartPrivateAsync();

    #region Batch Operations Tests

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Batch")]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithSingleGetRequest_ReturnsFeature()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "1",
                Method = "GET",
                Url = $"Features({TestLayerId},1)"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(1);

        var firstResponse = responses[0];
        firstResponse.GetProperty("id").GetString().Should().Be("1");
        firstResponse.GetProperty("status").GetInt32().Should().Be(200);
        var body = firstResponse.GetProperty("body");
        body.GetProperty("ObjectId").GetInt64().Should().Be(1);
        body.GetProperty("LayerId").GetInt32().Should().Be(TestLayerId);
        ODataTestHelpers.ParseAttributes(body).GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithPutRequest_ReplacesFeature()
    {
        var fixture = await StartMutableFixtureAsync();
        var createdId = await fixture.InsertFeatureAsync(TestLayerId, "Batch PUT Candidate");

        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "put-1",
                Method = "PUT",
                Url = $"Features({TestLayerId},{createdId})",
                Body = new Dictionary<string, object?>
                {
                    ["Attributes"] = new Dictionary<string, object?>
                    {
                        ["name"] = "Updated Via Put"
                    }
                }
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(1);
        var item = responses[0];
        item.GetProperty("status").GetInt32().Should().Be((int)HttpStatusCode.OK);
        var body = item.GetProperty("body");
        body.GetProperty("ObjectId").GetInt64().Should().Be(createdId);
        var attributes = ODataTestHelpers.ParseAttributes(body);
        attributes.GetProperty("name").GetString().Should().Be("Updated Via Put");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithFeatureRefRequest_ReturnsCanonicalReference()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "ref-1",
                Method = "GET",
                Url = $"Features(LayerId={TestLayerId},ObjectId=1)/$ref"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var item = document.RootElement.GetProperty("responses")[0];
        item.GetProperty("status").GetInt32().Should().Be(200);
        var odataId = item.GetProperty("body").GetProperty("@odata.id").GetString();
        odataId.Should().Contain($"/odata/Features(LayerId={TestLayerId},ObjectId=1)");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithFeatureValueRequest_ReturnsNotFound()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "value-1",
                Method = "GET",
                Url = $"Features(LayerId={TestLayerId},ObjectId=1)/$value"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var item = document.RootElement.GetProperty("responses")[0];
        item.GetProperty("status").GetInt32().Should().Be(404);
        item.GetProperty("body").GetProperty("error").GetProperty("code").GetString().Should().Be("ResourceNotFound");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithMultipleRequests_ReturnsAllResponses()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(
                new ODataBatchRequestItem
                {
                    Id = "1",
                    Method = "GET",
                    Url = $"Features({TestLayerId},1)"
                },
                new ODataBatchRequestItem
                {
                    Id = "2",
                    Method = "GET",
                    Url = $"Features({TestLayerId},2)"
                })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(2);

        responses[0].GetProperty("id").GetString().Should().Be("1");
        responses[0].GetProperty("status").GetInt32().Should().Be(200);
        responses[0].GetProperty("body").GetProperty("ObjectId").GetInt64().Should().Be(1);

        responses[1].GetProperty("id").GetString().Should().Be("2");
        responses[1].GetProperty("status").GetInt32().Should().Be(200);
        responses[1].GetProperty("body").GetProperty("ObjectId").GetInt64().Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithCreateRequest_CreatesFeature()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "create-1",
                Method = "POST",
                Url = $"Layers({TestLayerId})/Features",
                Body = new Dictionary<string, object?>
                {
                    ["Attributes"] = new Dictionary<string, object?>
                    {
                        ["name"] = "Batch Created City",
                        ["population"] = 100000L
                    }
                }
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(1);

        var firstResponse = responses[0];
        firstResponse.GetProperty("id").GetString().Should().Be("create-1");
        firstResponse.GetProperty("status").GetInt32().Should().Be(201);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithDeleteRequest_DeletesFeature()
    {
        var fixture = await StartMutableFixtureAsync();
        // Create a feature to delete
        var createdId = await fixture.InsertFeatureAsync(TestLayerId, "To Delete");

        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "delete-1",
                Method = "DELETE",
                Url = $"Features({TestLayerId},{createdId})"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        var firstResponse = responses[0];
        firstResponse.GetProperty("id").GetString().Should().Be("delete-1");
        firstResponse.GetProperty("status").GetInt32().Should().Be(204);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithInvalidRequest_ReturnsError()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "1",
                Method = "GET",
                Url = "Features(99999,1)" // Non-existent layer
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        var firstResponse = responses[0];
        firstResponse.GetProperty("status").GetInt32().Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithInvalidUrl_ReturnsBadRequestInResponse()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "invalid-url",
                Method = "GET",
                Url = "InvalidUrl"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(1);

        var firstResponse = responses[0];
        firstResponse.GetProperty("id").GetString().Should().Be("invalid-url");
        firstResponse.GetProperty("status").GetInt32().Should().Be(400);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithAtomicityGroupFailure_RollsBackChanges()
    {
        var fixture = await StartMutableFixtureAsync();
        var initialCount = await CountFeaturesAsync(fixture);

        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(
                new ODataBatchRequestItem
                {
                    Id = "invalid-1",
                    Method = "GET",
                    Url = "BadUrl",
                    AtomicityGroup = "group-1"
                },
                new ODataBatchRequestItem
                {
                    Id = "create-1",
                    Method = "POST",
                    Url = $"Layers({TestLayerId})/Features",
                    AtomicityGroup = "group-1",
                    Body = new Dictionary<string, object?>
                    {
                        ["Attributes"] = new Dictionary<string, object?>
                        {
                            ["name"] = "Atomic Group City",
                            ["population"] = 4242L
                        }
                    }
                })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var responses = document.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(2);

        int? invalidStatus = null;
        int? createStatus = null;
        foreach (var item in responses.EnumerateArray())
        {
            var id = item.GetProperty("id").GetString();
            var status = item.GetProperty("status").GetInt32();
            if (id == "invalid-1")
            {
                invalidStatus = status;
            }
            else if (id == "create-1")
            {
                createStatus = status;
            }
        }

        invalidStatus.Should().Be(400);
        createStatus.Should().Be(424);
        var finalCount = await CountFeaturesAsync(fixture);
        finalCount.Should().Be(initialCount);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithNamedKeyRequestForLayerZero_ReturnsFeature()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "named-keys",
                Method = "GET",
                Url = "Features(LayerId=0,ObjectId=1)"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        var batchResponses = document.RootElement.GetProperty("responses");
        batchResponses.GetArrayLength().Should().Be(1);
        batchResponses[0].GetProperty("status").GetInt32().Should().Be(200);
    }

    [IntegrationTheory]
    [InlineData("https://attacker.example/odata/Features(0,1)")]
    [InlineData("//attacker.example/odata/Features(0,1)")]
    [InlineData("/\\attacker.example/odata/Features(0,1)")]
    [InlineData("file:///odata/Features(0,1)")]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithAbsoluteSubrequestUrl_ReturnsBadRequestWithoutEchoingHost(string url)
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "absolute-url",
                Method = "GET",
                Url = url
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().NotContain("attacker.example");
        using var document = JsonDocument.Parse(payload);

        var batchResponses = document.RootElement.GetProperty("responses");
        batchResponses.GetArrayLength().Should().Be(1);
        batchResponses[0].GetProperty("status").GetInt32().Should().Be(400);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithCollectionGetRequest_ReturnsCollectionPayload()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "collection",
                Method = "GET",
                Url = "Layers(0)/Features?$top=2&$count=true"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        var batchResponses = document.RootElement.GetProperty("responses");
        batchResponses.GetArrayLength().Should().Be(1);

        var item = batchResponses[0];
        item.GetProperty("status").GetInt32().Should().Be(200);
        var body = item.GetProperty("body");
        body.GetProperty("value").GetArrayLength().Should().Be(2);
        body.GetProperty("@odata.count").GetInt64().Should().Be(15);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithCollectionGetFilterAndOrderBy_UsesSharedQueryPipeline()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "collection-filtered",
                Method = "GET",
                Url = "Layers(0)/Features?$filter=ObjectId gt 3&$orderby=ObjectId desc&$top=2"
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        var values = document.RootElement.GetProperty("responses")[0]
            .GetProperty("body")
            .GetProperty("value")
            .EnumerateArray()
            .Select(item => item.GetProperty("ObjectId").GetInt64())
            .ToArray();

        values.Should().Equal(15, 14);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithContentIdReference_FollowsCreatedEntity()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(
                new ODataBatchRequestItem
                {
                    Id = "create-city",
                    Method = "POST",
                    Url = $"Layers({TestLayerId})/Features",
                    Body = new Dictionary<string, object?>
                    {
                        ["Attributes"] = new Dictionary<string, object?>
                        {
                            ["name"] = "Batch Content-ID City"
                        }
                    }
                },
                new ODataBatchRequestItem
                {
                    Id = "fetch-created",
                    Method = "GET",
                    Url = "$create-city",
                    DependsOn = ["create-city"]
                })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        var responses = document.RootElement.GetProperty("responses")
            .EnumerateArray()
            .ToDictionary(
                item => item.GetProperty("id").GetString()!,
                item => item);

        responses["create-city"].GetProperty("status").GetInt32().Should().Be(201);
        responses["fetch-created"].GetProperty("status").GetInt32().Should().Be(200);
        responses["fetch-created"].GetProperty("body").GetProperty("name").GetString().Should().Be("Batch Content-ID City");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithFailedDependency_ReturnsDependencyFailed()
    {
        var fixture = await StartMutableFixtureAsync();
        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(
                new ODataBatchRequestItem
                {
                    Id = "bad",
                    Method = "GET",
                    Url = "BadUrl"
                },
                new ODataBatchRequestItem
                {
                    Id = "dependent",
                    Method = "GET",
                    Url = "Features(0,1)",
                    DependsOn = ["bad"]
                })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        var statuses = document.RootElement.GetProperty("responses")
            .EnumerateArray()
            .ToDictionary(
                item => item.GetProperty("id").GetString()!,
                item => item.GetProperty("status").GetInt32(),
                StringComparer.Ordinal);

        statuses["bad"].Should().Be(400);
        statuses["dependent"].Should().Be(424);
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithMultipartRequest_ReturnsMultipartResponse()
    {
        var fixture = await StartMutableFixtureAsync();
        const string boundary = "batch_123";
        var payload = string.Join("\r\n",
        [
            $"--{boundary}",
            "Content-Type: application/http",
            "Content-Transfer-Encoding: binary",
            string.Empty,
            "GET /odata/Features(0,1) HTTP/1.1",
            "Accept: application/json",
            string.Empty,
            $"--{boundary}--",
            string.Empty
        ]);

        using var content = new StringContent(payload, Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed;boundary={boundary}");

        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("multipart/mixed");
        response.Content.Headers.ContentType?.Parameters.Should()
            .Contain(p => p.Name == "boundary");

        var responseBody = await response.Content.ReadAsStringAsync();
        responseBody.Should().Contain("HTTP/1.1 200");
        responseBody.Should().Contain("OData-Version: 4.01");
    }

    [IntegrationTest]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_WithNonAtomicCreate_PublishesSingleMutationEvent()
    {
        // All segments are relative literal path fragments (not user input), so none can be
        // rooted and silently drop earlier arguments.
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await fixture.InitializeAsync();
        var since = DateTimeOffset.UtcNow;
        var name = $"Batch Single Event City {Guid.NewGuid():N}";

        var batchRequest = new ODataBatchRequest
        {
            Requests = ImmutableArray.Create(new ODataBatchRequestItem
            {
                Id = "create-single-event",
                Method = "POST",
                Url = $"Layers({TestLayerId})/Features",
                Body = new Dictionary<string, object?>
                {
                    ["Attributes"] = new Dictionary<string, object?>
                    {
                        ["name"] = name
                    }
                }
            })
        };

        var json = JsonSerializer.Serialize(batchRequest, ODataJsonContext.Default.ODataBatchRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync("/odata/$batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var changes = await ReadCommittedChangesForFeatureNamedAsync(fixture, name, since);
        changes.Should().Equal(("create", "OData"));
    }

    // The outbox is shared by every test host in the database and object ids repeat across fixture
    // schemas, so the change is matched on the created feature's unique name in the event payload.
    private static async Task<IReadOnlyList<(string Operation, string Protocol)>> ReadCommittedChangesForFeatureNamedAsync(
        WebAppFixture fixture, string name, DateTimeOffset since)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation, protocol
            FROM honua.feature_change_outbox
            WHERE layer_id = @layerId AND created_at >= @since AND strpos(event_payload::text, @name) > 0
            ORDER BY created_at, outbox_id
            """;
        command.Parameters.AddWithValue("layerId", TestLayerId);
        command.Parameters.AddWithValue("since", since);
        command.Parameters.AddWithValue("name", name);
        var changes = new List<(string Operation, string Protocol)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            changes.Add((reader.GetString(0), reader.GetString(1)));
        }

        return changes;
    }

    private static async Task<long> CountFeaturesAsync(WebAppFixture fixture)
    {
        var schema = fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM features WHERE layer_id = @layerId;";
        command.Parameters.AddWithValue("layerId", TestLayerId);

        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    #endregion

    #region Aggregation Tests

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithSimpleAggregate_ReturnsSumResult()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=aggregate(population with sum as TotalPopulation)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("@odata.context", out _).Should().BeTrue();
        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        var firstValue = values[0];
        firstValue.TryGetProperty("TotalPopulation", out var total).Should().BeTrue();
        total.GetDouble().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithGroupBy_ReturnsGroupedResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=groupby((state), aggregate(population with sum as TotalPop))");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        // Each result should have the state field and TotalPop
        foreach (var value in values.EnumerateArray())
        {
            value.TryGetProperty("state", out _).Should().BeTrue();
            value.TryGetProperty("TotalPop", out _).Should().BeTrue();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithCount_ReturnsCountResult()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=aggregate($count as TotalCount)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(1);

        var firstValue = values[0];
        firstValue.TryGetProperty("TotalCount", out var total).Should().BeTrue();
        total.GetInt32().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithAverage_ReturnsAverageResult()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=aggregate(population with avg as AvgPopulation)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(1);

        var firstValue = values[0];
        firstValue.TryGetProperty("AvgPopulation", out var avg).Should().BeTrue();
        avg.GetDouble().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithMinMax_ReturnsMinMaxResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=aggregate(population with min as MinPop, population with max as MaxPop)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(1);

        var firstValue = values[0];
        firstValue.TryGetProperty("MinPop", out var min).Should().BeTrue();
        firstValue.TryGetProperty("MaxPop", out var max).Should().BeTrue();

        min.GetDouble().Should().BeLessThan(max.GetDouble());
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithCompute_ReturnsComputedField()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=compute(population mul 2 as DoublePopulation)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        var firstValue = values[0];
        firstValue.TryGetProperty("population", out var population).Should().BeTrue();
        firstValue.TryGetProperty("DoublePopulation", out var doublePopulation).Should().BeTrue();

        var populationValue = population.GetInt64();
        doublePopulation.GetDouble().Should().Be(populationValue * 2d);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithComputeFloor_ReturnsFlooredField()
    {
        // floor() is the OData v4 canonical numeric function that makes histogram binning
        // first-class instead of requiring the x sub (x mod w) workaround.
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=compute(floor(area_sq_km) as FlooredArea)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        var firstValue = values[0];
        firstValue.TryGetProperty("area_sq_km", out var area).Should().BeTrue();
        firstValue.TryGetProperty("FlooredArea", out var flooredArea).Should().BeTrue();

        flooredArea.GetDouble().Should().Be(Math.Floor(area.GetDouble()));
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithComputeFloorBinning_ReturnsHistogramBins()
    {
        // floor(population div 1000000) buckets each city into a population band. This is the
        // real Analyst Workbench histogram query that previously required arithmetic workarounds.
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=compute(floor(population div 1000000) as PopBin)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        values.Should().NotBeEmpty();

        foreach (var value in values)
        {
            value.TryGetProperty("population", out var population).Should().BeTrue();
            value.TryGetProperty("PopBin", out var popBin).Should().BeTrue();
            popBin.GetDouble().Should().Be(Math.Floor(population.GetInt64() / 1000000d));
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithComputeModulo_ReturnsRemainder()
    {
        // mod is now part of the documented compute grammar (the binning building block).
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=compute(population mod 1000000 as PopRemainder)");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        values.Should().NotBeEmpty();

        var first = values[0];
        first.TryGetProperty("population", out var population).Should().BeTrue();
        first.TryGetProperty("PopRemainder", out var remainder).Should().BeTrue();
        remainder.GetDouble().Should().Be(population.GetInt64() % 1000000);
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithFilter_ReturnsFilteredFeatures()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=filter(state eq 'California')");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        values.Should().HaveCount(5);

        foreach (var value in values)
        {
            value.TryGetProperty("state", out var state).Should().BeTrue();
            state.GetString().Should().Be("California");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithoutApplyParam_ReturnsError()
    {
        var response = await _client.GetAsync($"/odata/Features({TestLayerId})/$apply");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue();
        error.GetProperty("code").GetString().Should().Be("InvalidQueryOption");
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_WithInvalidExpression_ReturnsError()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$apply?$apply=aggregate(population as Total)");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue();
        error.GetProperty("code").GetString().Should().Be("InvalidQueryOption");
    }

    [IntegrationTest]
    [Operation(Operations.ODataApply)]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task Apply_NonExistentLayer_ReturnsNotFound()
    {
        var response = await _client.GetAsync(
            "/odata/Features(99999)/$apply?$apply=aggregate(population with sum as Total)");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region Search Tests

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Search")]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithSimpleTerm_ReturnsMatchingFeatures()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=San");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("@odata.context", out _).Should().BeTrue();
        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithAndTerms_ReturnsIntersection()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=San AND California");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var attributes in values.EnumerateArray().Select(ODataTestHelpers.ParseAttributes))
        {
            var name = attributes.GetProperty("name").GetString() ?? string.Empty;
            var state = attributes.GetProperty("state").GetString() ?? string.Empty;

            name.Should().Contain("San");
            state.Should().Be("California");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithOrTerms_ReturnsUnion()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=Seattle OR Phoenix");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        var objectIds = values.Select(value => value.GetProperty("ObjectId").GetInt64()).ToArray();

        objectIds.Should().Contain(6L);
        objectIds.Should().Contain(10L);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithQuotedPhrase_ReturnsMatchingFeatures()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=\"Los Angeles\"");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithNotTerm_ExcludesMatches()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=NOT San");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var attributes in values.EnumerateArray().Select(ODataTestHelpers.ParseAttributes))
        {
            var name = attributes.GetProperty("name").GetString() ?? string.Empty;
            name.Contains("San", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithCount_ReturnsCountAndResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=City&$count=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("@odata.count", out var count).Should().BeTrue();
        count.GetInt64().Should().Be(8);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(8);
        var names = values.EnumerateArray()
            .Select(ODataTestHelpers.ParseAttributes)
            .Select(attributes => attributes.GetProperty("name").GetString())
            .ToArray();
        names.Should().Contain(["Salt Lake City", "Virtual City"]);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithTopSkip_ReturnsPaginatedResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=City&$top=2&$skip=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeLessThanOrEqualTo(2);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search with filter/orderby/select/expand")]
    public async Task SearchEndpoint_WithFilterOrderBySelectAndExpand_AppliesAllOptions()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})/$search?$search=San&$filter=state eq 'California'&$orderby=ObjectId desc&$select=ObjectId,LayerId,name,state&$expand=Landmarks&$top=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(1);

        var feature = values[0];
        feature.TryGetProperty("ObjectId", out _).Should().BeTrue();
        feature.TryGetProperty("LayerId", out _).Should().BeTrue();
        feature.TryGetProperty("name", out _).Should().BeTrue();
        feature.TryGetProperty("state", out var state).Should().BeTrue();
        feature.TryGetProperty("Geometry", out _).Should().BeFalse();
        feature.TryGetProperty("Landmarks", out var landmarks).Should().BeTrue();
        landmarks.ValueKind.Should().Be(JsonValueKind.Array);
        state.GetString().Should().Be("California");
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_WithoutSearchParam_ReturnsError()
    {
        var response = await _client.GetAsync($"/odata/Features({TestLayerId})/$search");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue();
        error.GetProperty("code").GetString().Should().Be("InvalidQueryOption");
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task Search_NonExistentLayer_ReturnsNotFound()
    {
        var response = await _client.GetAsync(
            "/odata/Features(99999)/$search?$search=test");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})?$search")]
    public async Task SearchQueryOption_WithFilterOrderByAndSelect_AppliesAllOptions()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$search=San&$filter=state eq 'California'&$orderby=ObjectId desc&$select=ObjectId,LayerId,name,state&$top=2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        values.Should().NotBeEmpty();
        values.Count.Should().BeLessThanOrEqualTo(2);

        foreach (var value in values)
        {
            value.TryGetProperty("ObjectId", out _).Should().BeTrue();
            value.TryGetProperty("LayerId", out _).Should().BeTrue();
            value.TryGetProperty("name", out var name).Should().BeTrue();
            value.TryGetProperty("state", out var state).Should().BeTrue();
            value.TryGetProperty("Geometry", out _).Should().BeFalse();

            (name.GetString() ?? string.Empty).Should().Contain("San");
            state.GetString().Should().Be("California");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})?$search with $expand")]
    public async Task SearchQueryOption_WithExpand_IncludesRelatedEntities()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$search=San&$expand=Landmarks&$top=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeGreaterThan(0);
        values[0].TryGetProperty("Landmarks", out var landmarks).Should().BeTrue();
        landmarks.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features?$search")]
    public async Task SearchQueryOption_AllLayersRoute_WithLayerFilter_ReturnsResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features?$search=San&$filter=LayerId eq {TestLayerId} and state eq 'California'&$top=3");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value").EnumerateArray().ToList();
        values.Should().NotBeEmpty();
        values.All(value => value.GetProperty("LayerId").GetInt32() == TestLayerId).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.ODataSearch)]
    [Endpoint("GET /odata/Features({layerId})?$apply with $search")]
    public async Task SearchQueryOption_WithApplyCombination_ReturnsBadRequest()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$search=San&$apply=aggregate(population with sum as TotalPopulation)");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Compute Tests

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})?$compute")]
    public async Task Features_WithCompute_ReturnsComputedProperty()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$top=1&$compute=population div 1000 as PopulationThousands");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var feature = document.RootElement.GetProperty("value")[0];
        feature.TryGetProperty("PopulationThousands", out var computed).Should().BeTrue();
        computed.ValueKind.Should().Be(JsonValueKind.Number);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})?$compute with $select")]
    public async Task Features_WithComputeAndSelect_ReturnsComputedAlias()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$top=1&$select=ObjectId,PopulationThousands&$compute=population div 1000 as PopulationThousands");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var feature = document.RootElement.GetProperty("value")[0];
        feature.TryGetProperty("ObjectId", out _).Should().BeTrue();
        feature.TryGetProperty("PopulationThousands", out _).Should().BeTrue();
        feature.TryGetProperty("population", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Features({layerId})?$compute with malformed delimiter")]
    public async Task Features_WithMalformedComputeDelimiter_ReturnsBadRequest()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$top=1&$compute=population div 1000 as PopulationThousands,");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Expand Tests

    [IntegrationTest]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})?$expand")]
    public async Task Features_WithExpand_ReturnsODataVersionHeader()
    {
        // Verify endpoint accepts $expand and returns OData headers
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$expand=Landmarks");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("OData-Version", out var values).Should().BeTrue();
        values.Should().Contain("4.01");
    }

    [IntegrationTest]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})?$expand")]
    public async Task Features_WithExpandAndFilter_ReturnsFilteredResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$expand=Landmarks&$filter=ObjectId eq 1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().Be(1);

        var feature = values[0];
        feature.TryGetProperty("Landmarks", out var landmarks).Should().BeTrue();
        landmarks.ValueKind.Should().Be(JsonValueKind.Array);

        var landmarkNames = landmarks.EnumerateArray()
            .Select(e => ODataTestHelpers.ParseAttributes(e).GetProperty("name").GetString())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

        landmarkNames.Should().Contain("Golden Gate Bridge");
        landmarkNames.Should().Contain("Coit Tower");
    }

    [IntegrationTest]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})?$expand")]
    public async Task Features_WithExpandAndTop_ReturnsPaginatedResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$expand=Landmarks&$top=5");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var values = document.RootElement.GetProperty("value");
        values.GetArrayLength().Should().BeLessThanOrEqualTo(5);
    }

    [IntegrationTest]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})?$expand with options")]
    public async Task Features_WithExpandOptions_ReturnsExpandedResults()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$expand=Landmarks($select=name)&$filter=ObjectId eq 1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseContent);

        var feature = document.RootElement.GetProperty("value")[0];
        feature.TryGetProperty("Landmarks", out var landmarks).Should().BeTrue();
        landmarks.ValueKind.Should().Be(JsonValueKind.Array);
        landmarks.GetArrayLength().Should().BeGreaterThan(0);
        var landmark = landmarks[0];
        landmark.TryGetProperty("name", out _).Should().BeTrue();
        landmark.TryGetProperty("Geometry", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.ODataExpand)]
    [Endpoint("GET /odata/Features({layerId})?$expand with nested path")]
    public async Task Features_WithNestedExpandPath_ReturnsBadRequest()
    {
        var response = await _client.GetAsync(
            $"/odata/Features({TestLayerId})?$expand=Landmarks/SubItems");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion
}
