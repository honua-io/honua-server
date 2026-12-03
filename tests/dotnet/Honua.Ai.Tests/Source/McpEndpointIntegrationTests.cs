// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using AuthenticationExtensions = Honua.Infrastructure.Authentication.AuthenticationExtensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
// One default host serves every case: each case opens its own MCP sessions (the per-principal
// cap evicts least-recently-used sessions, never the one a case just opened), stores only uniquely
// named temporary artifacts, and changes no host configuration, tool, prompt or resource registration.
public sealed class McpEndpointIntegrationTests : IClassFixture<WebAppFixture>
{
    private const string JsonMediaType = "application/json";

    private readonly WebAppFixture _fixture;
    private readonly HttpClient _client;

    public McpEndpointIntegrationTests(WebAppFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Initialize_WithSupportedVersion_NegotiatesAndReturnsServerInfo()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(JsonMediaType);

        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        root.GetProperty("id").GetInt32().Should().Be(1);
        // The context omits null properties, so the absent "error" field signals success.
        root.TryGetProperty("error", out _).Should().BeFalse();

        var result = root.GetProperty("result");
        result.GetProperty("protocolVersion").GetString().Should().Be("2025-03-26");
        result.GetProperty("serverInfo").GetProperty("name").GetString().Should().Be("honua.operator.mcp");
        result.GetProperty("capabilities").GetProperty("tools").Should().NotBeNull();
        result.GetProperty("capabilities").GetProperty("resources").Should().NotBeNull();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Initialize_With2025_06_18_NegotiatesThatRevision()
    {
        // The server negotiates the requested revision (which
        // adds the native tool outputSchema field this server publishes).
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":"2025-06-18",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        document.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString()
            .Should().Be("2025-06-18");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Initialize_WithUnsupportedVersion_FallsBackToLatestServerVersion()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":2,"method":"initialize","params":{
                "protocolVersion":"1999-01-01",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        // Spec requires the server to advertise a version it actually supports
        // when the client asks for one it does not implement: the latest
        // supported revision.
        root.GetProperty("result").GetProperty("protocolVersion").GetString().Should().Be("2025-06-18");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Initialize_WithoutParams_ReturnsInvalidArgumentJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":3,"method":"initialize"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetInt32().Should().Be(3);
        var error = root.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("protocolVersion");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Initialize_MissingClientInfo_ReturnsInvalidArgumentJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":4,"method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("clientInfo");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task NotificationsInitialized_AcceptedWithEmptyBody()
    {
        var initialize = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"hello-1","method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);
        initialize.StatusCode.Should().Be(HttpStatusCode.OK);

        // Per JSON-RPC 2.0 the notification has no `id`; per the MCP HTTP
        // transport the server must return 202 Accepted with no body.
        var notification = await PostRpcAsync("""
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """);

        notification.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var bodyBytes = await notification.Content.ReadAsByteArrayAsync();
        bodyBytes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task UnknownNotification_AcceptedSilentlyWithoutBody()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","method":"notifications/unknown"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var bodyBytes = await response.Content.ReadAsByteArrayAsync();
        bodyBytes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task NotificationsInitialized_WithId_IsRejectedAsInvalidRequest()
    {
        // JSON-RPC 2.0 and the MCP 2025-03-26 schema forbid an id on
        // notifications; a `notifications/*` method that carries an id is
        // not a real notification and must be surfaced as invalid_request
        // rather than silently dropped with HTTP 202.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":42,"method":"notifications/initialized"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetInt32().Should().Be(42);
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32600);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("notifications");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task NonNotificationMethod_WithoutId_IsRejectedAsInvalidRequest()
    {
        // MCP 2025-03-26: only `notifications/*` methods may omit id. A plain
        // request method (initialize, tools/list, tools/call, resources/read)
        // that lacks an id is malformed and must surface as invalid_request
        // with id: null, rather than being silently accepted as a notification
        // with HTTP 202.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32600);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("initialize");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task MalformedEnvelope_WithoutId_IsRejectedAsInvalidRequest()
    {
        // A valid JSON object that fails McpJsonRpcRequest deserialization
        // (here `method` is a number instead of a string) must not be
        // silently accepted as a notification just because it lacks an id —
        // clients need an explicit signal that their payload was rejected.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","method":42}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task UnknownNotification_WithId_IsRejectedAsInvalidRequest()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"n-1","method":"notifications/unknown"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("n-1");
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task UnknownMethod_ReturnsMethodNotFoundJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"probe-1","method":"nonexistent/method"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("probe-1");
        var error = root.GetProperty("error");
        // JSON-RPC 2.0 reserves -32601 for method-not-found.
        error.GetProperty("code").GetInt32().Should().Be(-32601);
        error.GetProperty("message").GetString().Should().Contain("nonexistent/method");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("not_found");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task MalformedJson_ReturnsParseErrorJsonRpcCode()
    {
        var response = await PostRpcAsync("{not-json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        // JSON-RPC 2.0 requires the response id to be explicit null when the
        // server cannot determine the client's original id.
        root.TryGetProperty("id", out var id).Should().BeTrue();
        id.ValueKind.Should().Be(JsonValueKind.Null);

        var error = root.GetProperty("error");
        // JSON-RPC 2.0 reserves -32700 for parse errors.
        error.GetProperty("code").GetInt32().Should().Be(-32700);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task EmptyBody_ReturnsParseErrorWithNullId()
    {
        var response = await PostRpcAsync(string.Empty);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.TryGetProperty("id", out var id).Should().BeTrue();
        id.ValueKind.Should().Be(JsonValueKind.Null);

        var error = root.GetProperty("error");
        // An empty body is not valid JSON — it must surface as parse error.
        error.GetProperty("code").GetInt32().Should().Be(-32700);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task PrimitiveBody_ReturnsInvalidRequestWithNullId()
    {
        // A valid JSON number is not a valid JSON-RPC envelope, so the transport
        // surfaces -32600 invalid_request rather than -32700 parse_error.
        var response = await PostRpcAsync("42");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task NullId_IsRejectedAsInvalidRequest()
    {
        // MCP restricts request ids to string or integer; an explicit null id is
        // reserved for error responses when the server cannot determine the id.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":null,"method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BooleanId_IsRejectedAsInvalidRequest()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":true,"method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task FractionalId_IsRejectedAsInvalidRequest()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1.5,"method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task LargeIntegerId_IsAcceptedAndEchoedVerbatim()
    {
        // JSON's numeric model has no maximum, and MCP only requires the id to
        // be a string or integer. Validate by syntax, not by Int64 range, so
        // clients that generate very large integer ids still receive a
        // well-formed response echoing the original id token.
        const string bigId = "99999999999999999999";
        var response = await PostRpcAsync($$"""
            {"jsonrpc":"2.0","id":{{bigId}},"method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.TryGetProperty("error", out _).Should().BeFalse();
        var id = root.GetProperty("id");
        id.ValueKind.Should().Be(JsonValueKind.Number);
        id.GetRawText().Should().Be(bigId);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task ObjectId_IsRejectedAsInvalidRequest()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":{"nested":"value"},"method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BatchWithMultipleRequests_ReturnsArrayOfResponses()
    {
        var response = await PostRpcAsync("""
            [
              {"jsonrpc":"2.0","id":1,"method":"tools/list"},
              {"jsonrpc":"2.0","id":"a","method":"resources/list"}
            ]
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.ValueKind.Should().Be(JsonValueKind.Array);
        root.GetArrayLength().Should().Be(2);

        var ids = root.EnumerateArray().Select(e => e.GetProperty("id")).ToArray();
        ids.Should().Contain(e => e.ValueKind == JsonValueKind.Number && e.GetInt32() == 1);
        ids.Should().Contain(e => e.ValueKind == JsonValueKind.String && e.GetString() == "a");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BatchOfOnlyNotifications_ReturnsAccepted()
    {
        var response = await PostRpcAsync("""
            [
              {"jsonrpc":"2.0","method":"notifications/initialized"},
              {"jsonrpc":"2.0","method":"notifications/unknown"}
            ]
            """);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var bodyBytes = await response.Content.ReadAsByteArrayAsync();
        bodyBytes.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BatchMixedWithNotification_ReturnsOnlyResponseForRequest()
    {
        var response = await PostRpcAsync("""
            [
              {"jsonrpc":"2.0","id":7,"method":"tools/list"},
              {"jsonrpc":"2.0","method":"notifications/initialized"}
            ]
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.ValueKind.Should().Be(JsonValueKind.Array);
        root.GetArrayLength().Should().Be(1);
        root[0].GetProperty("id").GetInt32().Should().Be(7);
        root[0].TryGetProperty("error", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task EmptyBatch_ReturnsInvalidRequestWithNullId()
    {
        var response = await PostRpcAsync("[]");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        // Per JSON-RPC 2.0 §6 an empty batch is itself an invalid request —
        // the server responds with a single response object, not an array.
        root.ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BatchContainingInitialize_IsRejectedAsInvalidRequest()
    {
        // MCP 2025-03-26 lifecycle: the `initialize` request MUST NOT be
        // part of a JSON-RPC batch. The server rejects the entire batch
        // with a single invalid_request response object whose id is null
        // rather than dispatching other elements alongside it.
        var response = await PostRpcAsync("""
            [
              {"jsonrpc":"2.0","id":"init-1","method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
              }},
              {"jsonrpc":"2.0","id":1,"method":"tools/list"}
            ]
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32600);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("initialize");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task BatchWithInvalidElement_ReturnsPerElementInvalidRequestError()
    {
        var response = await PostRpcAsync("""
            [
              {"jsonrpc":"2.0","id":1,"method":"tools/list"},
              "not-an-object"
            ]
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.ValueKind.Should().Be(JsonValueKind.Array);
        root.GetArrayLength().Should().Be(2);
        var errorElement = root.EnumerateArray()
            .FirstOrDefault(e => e.TryGetProperty("error", out _));
        errorElement.ValueKind.Should().NotBe(JsonValueKind.Undefined);
        errorElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32600);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/templates/list")]
    public async Task ResourceTemplatesList_AdvertisesParameterizedUris()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"tpl-1","method":"resources/templates/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var templates = root.GetProperty("result").GetProperty("resourceTemplates");
        templates.ValueKind.Should().Be(JsonValueKind.Array);
        var uriTemplates = templates.EnumerateArray()
            .Select(t => t.GetProperty("uriTemplate").GetString())
            .ToArray();
        uriTemplates.Should().Contain("honua://jobs/{jobId}");
        uriTemplates.Should().Contain("honua://jobs/{jobId}/results");
        uriTemplates.Should().Contain("honua://workspaces/{workspaceId}");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ToolsList_DefaultComposition_AdvertisesGeocodeAndRouteTools()
    {
        var tools = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var cursorParameter = cursor is null
                ? string.Empty
                : ",\"cursor\":" + JsonSerializer.Serialize(cursor);
            var response = await PostRpcAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":\"tools-1\",\"method\":\"tools/list\",\"params\":{\"view\":\"full\""
                + cursorParameter + "}}");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = await ReadJsonAsync(response);
            var result = document.RootElement.GetProperty("result");
            tools.AddRange(result.GetProperty("tools").EnumerateArray().Select(tool => tool.Clone()));
            cursor = result.TryGetProperty("nextCursor", out var nextCursor)
                ? nextCursor.GetString()
                : null;
        }
        while (cursor is not null);

        var names = tools
            .Select(t => t.GetProperty("name").GetString())
            .ToArray();

        names.Should().Contain("honua_geocode_address");
        names.Should().Contain("honua_solve_route");

        var geocode = tools.Single(t =>
            t.GetProperty("name").GetString() == "honua_geocode_address");
        geocode.GetProperty("inputSchema").GetProperty("required").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain("address");

        var route = tools.Single(t =>
            t.GetProperty("name").GetString() == "honua_solve_route");
        route.GetProperty("inputSchema").GetProperty("required").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain("stops");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ToolsList_WithInvalidCursor_ReturnsInvalidParamsJsonRpcError()
    {
        // MCP 2025-03-26 pagination: an unparseable/expired cursor must surface as
        // the JSON-RPC -32602 invalid-params error so the client restarts paging.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"page-bad","method":"tools/list","params":{"cursor":"not-a-cursor"}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("page-bad");
        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32602);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ToolsList_WhenSinglePage_OmitsNextCursor()
    {
        // The default page size comfortably holds the composed tool catalog, so a
        // single-page result must omit nextCursor entirely (WhenWritingNull) —
        // proving the pagination plumbing is additive and backward compatible.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"page-1","method":"tools/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");

        result.GetProperty("tools").ValueKind.Should().Be(JsonValueKind.Array);
        result.TryGetProperty("nextCursor", out _).Should().BeFalse(
            "a single-page list must not advertise a nextCursor");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/list")]
    public async Task ResourcesList_ExcludesParameterizedUris()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"list-1","method":"resources/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var resources = root.GetProperty("result").GetProperty("resources");
        var uris = resources.EnumerateArray()
            .Select(t => t.GetProperty("uri").GetString())
            .ToArray();
        uris.Should().NotContain(u => u != null && u.Contains('{'));
        uris.Should().Contain("honua://catalog/processes");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_WithToolExecutionFailure_SurfacesIsErrorInsideResult()
    {
        // honua_get_job_results throws GeoprocessingValidationException for a blank
        // job id. Per MCP 2025-03-26 tool execution errors must appear inside
        // result with isError: true so the client can read a structured
        // envelope without parsing JSON-RPC protocol errors.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"err-1","method":"tools/call","params":{"name":"honua_get_job_results","arguments":{"jobId":""}}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("err-1");
        root.TryGetProperty("error", out _).Should().BeFalse();

        var result = root.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("error");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DirectMutatingToolsOnMcpRoute_FailClosedWithApprovalRequired()
    {
        var cancelResponse = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"gate-cancel","method":"tools/call","params":{"name":"honua_cancel_job","arguments":{"jobId":"job-1"}}}
            """);
        cancelResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var cancelDoc = await ReadJsonAsync(cancelResponse);
        var cancelResult = cancelDoc.RootElement.GetProperty("result");
        cancelResult.GetProperty("isError").GetBoolean().Should().BeTrue();
        var cancelStructured = cancelResult.GetProperty("structuredContent");
        cancelStructured.GetProperty("code").GetString().Should().Be("failed_precondition");
        cancelStructured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();

        var executeResponse = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"gate-execute","method":"tools/call","params":{"name":"honua_execute_plan","arguments":{"plan":{"planId":"gate-plan","steps":[{"stepId":"buffer","kind":"Geoprocess","processId":"geometry.buffer","inputs":{"wkb":"AQEAAAAAAAAAAAAAAAAAAAAAAAAA","srid":"3857","distance":"10"}}],"outputs":["FeatureLayer"]}}}}
            """);
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var executeDoc = await ReadJsonAsync(executeResponse);
        var executeResult = executeDoc.RootElement.GetProperty("result");
        executeResult.GetProperty("isError").GetBoolean().Should().BeTrue();
        var executeStructured = executeResult.GetProperty("structuredContent");
        executeStructured.GetProperty("code").GetString().Should().Be("failed_precondition");
        executeStructured.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        executeStructured.GetProperty("policyRef").GetString().Should().Be(ExecutePlanTool.AgentApprovalPolicyRef);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task ToolsCall_PlanWithNullStepEntry_SurfacesInvalidArgumentInsideResult()
    {
        // Malformed {"steps":[null]} would otherwise dereference step.Kind and
        // turn into a NullReferenceException that the tool envelope renders as
        // an internal error. The invariant is that plan-shape validation
        // failures stay on the invalid_argument path inside the isError result.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"null-step","method":"tools/call","params":{
                "name":"honua_validate_plan",
                "arguments":{"plan":{"planId":"plan-1","steps":[null]}}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("null-step");
        root.TryGetProperty("error", out _).Should().BeFalse();

        var result = root.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should().Contain("step at index 0");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task ToolsCall_UnknownToolName_ReturnsInvalidParamsJsonRpcError()
    {
        // Protocol-level param errors (unknown tool name) stay as JSON-RPC
        // invalid_params; only tool-execution failures move to isError.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"unk-1","method":"tools/call","params":{"name":"honua_does_not_exist","arguments":{}}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32602);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ResourcesRead_UnknownUri_ReturnsResourceNotFoundJsonRpcCode()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"rr-1","method":"resources/read","params":{"uri":"honua://unknown/thing"}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        // MCP 2025-03-26 reserves -32002 for unknown resource URIs.
        error.GetProperty("code").GetInt32().Should().Be(-32002);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("not_found");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task ToolsCall_WithMalformedParams_ReturnsInvalidArgumentJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"call-bad","method":"tools/call","params":["not","an","object"]}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("call-bad");
        var error = root.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task ResourcesRead_WithMalformedParams_ReturnsInvalidArgumentJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"read-bad","method":"resources/read","params":"not-an-object"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.GetProperty("id").GetString().Should().Be("read-bad");
        var error = root.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Initialize_AdvertisesPromptsCapability()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"caps-1","method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var capabilities = root.GetProperty("result").GetProperty("capabilities");
        capabilities.TryGetProperty("prompts", out var prompts).Should().BeTrue(
            "the server must advertise the prompts capability so clients discover prompts/list");
        prompts.GetProperty("listChanged").GetBoolean().Should().BeFalse(
            "the curated prompt catalog is static");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "prompts/list")]
    public async Task PromptsList_AdvertisesCuratedCatalog()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"prompts-1","method":"prompts/list"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var prompts = root.GetProperty("result").GetProperty("prompts");
        prompts.ValueKind.Should().Be(JsonValueKind.Array);
        var names = prompts.EnumerateArray()
            .Select(p => p.GetProperty("name").GetString())
            .ToArray();

        names.Should().Contain("site_selection_analysis");
        names.Should().Contain("hazard_assessment");
        names.Should().Contain("permit_review");
        names.Should().Contain("dashboard_scaffolding");
        names.Should().Contain("setup_and_publish");

        var siteSelection = prompts.EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == "site_selection_analysis");
        siteSelection.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
        siteSelection.GetProperty("arguments").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString())
            .Should().Contain("objective");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "prompts/get")]
    public async Task PromptsGet_RendersMessagesWithSubstitutedArguments()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"prompts-get-1","method":"prompts/get","params":{
                "name":"site_selection_analysis",
                "arguments":{"objective":"a new fire station","studyArea":"Travis County"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        root.TryGetProperty("error", out _).Should().BeFalse();
        var result = root.GetProperty("result");
        var messages = result.GetProperty("messages");
        messages.GetArrayLength().Should().BeGreaterThan(0);

        var first = messages[0];
        first.GetProperty("role").GetString().Should().Be("user");
        var text = first.GetProperty("content").GetProperty("text").GetString();
        text.Should().Contain("a new fire station");
        text.Should().Contain("Travis County");
        text.Should().NotContain("{objective}");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task PromptsGet_MissingRequiredArgument_ReturnsInvalidParamsJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"prompts-get-bad","method":"prompts/get","params":{
                "name":"hazard_assessment",
                "arguments":{"hazard":"100-year flood"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32602);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("exposureLayer");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task PromptsGet_UnknownPromptName_ReturnsInvalidParamsJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"prompts-get-unk","method":"prompts/get","params":{"name":"does_not_exist"}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32602);
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task PromptsGet_WithoutName_ReturnsInvalidArgumentJsonRpcError()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":"prompts-get-noname","method":"prompts/get","params":{"arguments":{}}}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var root = document.RootElement;

        var error = root.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("invalid_argument");
        error.GetProperty("message").GetString().Should().Contain("prompt name");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "initialize")]
    public async Task Initialize_Success_IssuesMcpSessionIdHeader()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // Streamable-HTTP transport: a successful initialize establishes a
        // session and returns its id on the Mcp-Session-Id response header.
        response.Headers.TryGetValues("Mcp-Session-Id", out var values).Should().BeTrue();
        var sessionId = values!.Single();
        sessionId.Should().NotBeNullOrWhiteSpace();
        // Session ids must contain only visible ASCII per the spec; hex satisfies it.
        sessionId.Should().MatchRegex("^[0-9a-f]+$");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Initialize_Failure_DoesNotIssueSessionHeader()
    {
        // A rejected initialize (missing params) must not establish a session.
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize"}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Request_WithIssuedSessionId_IsAccepted()
    {
        var sessionId = await InitializeAndGetSessionIdAsync();

        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Request_WithUnknownWellFormedSessionId_Returns404()
    {
        // An id no instance holds must be refused with the Streamable-HTTP 404 so
        // the client re-initializes, never served session-less with the default
        // view. Serving it statelessly is the opt-in Mcp:StatelessSessionFallback
        // development convenience (on by default only in Development), covered by
        // McpStatelessSessionFallbackEnabledTests.
        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: "deadbeefdeadbeefdeadbeefdeadbeef");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.TryGetValues("Mcp-Session-Id", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Request_WithMalformedSessionId_Returns404()
    {
        // The stateless fallback only applies to well-formed ids —
        // visible ASCII per the Streamable-HTTP spec. An id containing a space
        // could never have been minted by a spec-compliant server, so it keeps
        // the strict 404.
        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: "dead beef");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    public async Task Request_WithOverlongSessionId_Returns404()
    {
        // The stateless fallback bounds the id length (server-minted ids
        // are 64 hex chars, stateless tokens at most 172); an overlong id keeps the strict 404.
        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId: new string('a', 257));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("DELETE /mcp")]
    public async Task Delete_TerminatesSession_AndSubsequentPostReturns404()
    {
        var sessionId = await InitializeAndGetSessionIdAsync();

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        deleteRequest.Headers.Add("Mcp-Session-Id", sessionId);
        var deleteResponse = await _client.SendAsync(deleteRequest);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // A terminated session validates as unknown and answers the strict spec
        // 404 so the client re-initializes.
        var afterDelete = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
            sessionId);
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("DELETE /mcp")]
    public async Task Delete_UnknownSession_Returns404()
    {
        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        deleteRequest.Headers.Add("Mcp-Session-Id", "00000000000000000000000000000000");
        var response = await _client.SendAsync(deleteRequest);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Request_WithEventStreamAccept_ReturnsSseMessageFrame()
    {
        // Streamable-HTTP: when the client accepts text/event-stream the server
        // may answer a POST with a single SSE `message` event carrying the
        // JSON-RPC response, rather than a plain application/json body.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent("""{"jsonrpc":"2.0","id":"sse-1","method":"tools/list"}""")
        };
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("event: message");
        body.Should().Contain("data: ");

        // The data line must carry a parseable JSON-RPC response with the echoed id.
        var dataLine = body
            .Split('\n')
            .Single(line => line.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        using var document = JsonDocument.Parse(dataLine);
        document.RootElement.GetProperty("id").GetString().Should().Be("sse-1");
        document.RootElement.GetProperty("result").GetProperty("tools").ValueKind
            .Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /mcp")]
    public async Task Get_ByDefault_Returns405WithAllowHeader()
    {
        // Server-initiated streaming is off by default, so the optional
        // GET /mcp stream MUST answer 405 + Allow per the Streamable-HTTP spec.
        // A spec-compliant SDK client tolerates this and skips the stream —
        // instead of hanging it at a non-streaming ingress and treating its
        // teardown as session loss. The default-off posture makes the temporary
        // CloudFront edge shim removable.
        var sessionId = await InitializeAndGetSessionIdAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        var allow = response.Content.Headers.Allow;
        allow.Should().Contain("POST");
        allow.Should().Contain("DELETE");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Request_WithSessionBoundToDifferentPrincipal_ReturnsStructuredAuthError()
    {
        // A3 binding: a session is bound at initialize to the principal
        // that established it; a different identity presenting the id must get a
        // structured, re-auth-signalling error rather than riding the session.
        // The test fixture's dev-auth bypass authenticates every HTTP request as
        // the same test principal, so seed a session bound to a *different*
        // principal directly through the server's session registry and present
        // its id over HTTP end to end.
        var sessions = _fixture.Services
            .GetRequiredService<Honua.Ai.Protocols.Mcp.McpSessionManager>();
        var sessionId = await sessions.TryCreateSessionAsync(
            "sub:someone-else", false, null, CancellationToken.None);
        sessionId.Should().NotBeNull();

        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be("permission_denied");
        error.GetProperty("data").GetProperty("requiresReauthentication").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Request_WithSessionBoundToSamePrincipal_IsAccepted()
    {
        // The binding rejects only a *different* principal: the identity that
        // established the session (the fixture's test principal, identical on
        // both requests) continues to use it normally.
        var sessionId = await InitializeAndGetSessionIdAsync();

        var response = await PostRpcAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            sessionId);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task ResourcesRead_TemporaryArtifact_ReturnsOriginalPngThroughRegisteredHttpHandler()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        await using var scope = _fixture.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-API-Key"] = WebAppFixture.SharedAdminPassword;
        var owner = await context.AuthenticateAsync(AuthenticationExtensions.ApiKeyScheme);
        owner.Succeeded.Should().BeTrue("the fixture client uses the same bootstrap credential");
        context.User = owner.Principal!;
        context.Request.Path = "/mcp";
        var tenantMiddleware = ActivatorUtilities.CreateInstance<TenantContextMiddleware>(
            scope.ServiceProvider, (RequestDelegate)(_ => Task.CompletedTask));
        await tenantMiddleware.InvokeAsync(context);
        var store = scope.ServiceProvider.GetRequiredService<ITemporaryFileService>();
        var uri = await store.StoreTemporaryFileAsync(png, "image/png", principal: context.User);
        var sessionId = await InitializeAndGetSessionIdAsync();
        using var response = await PostRpcAsync(
            $$"""{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":{{JsonSerializer.Serialize(uri)}} } }""", sessionId);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        var content = document.RootElement.GetProperty("result").GetProperty("contents")[0];
        content.GetProperty("uri").GetString().Should().Be(uri);
        content.GetProperty("mimeType").GetString().Should().Be("image/png");
        Convert.FromBase64String(content.GetProperty("blob").GetString()!).Should().Equal(png);
        content.TryGetProperty("text", out _).Should().BeFalse();
        using var httpArtifact = await _client.GetAsync(uri);
        httpArtifact.StatusCode.Should().Be(HttpStatusCode.OK);
        (await httpArtifact.Content.ReadAsByteArrayAsync()).Should().Equal(png);
    }

    [IntegrationTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ToolsList_WithHttpWorkflowView_SelectsConfigureWithoutMeta(bool useQuery)
    {
        // A stock client sends the configured URL/headers on initialize and tools/list.
        var url = useQuery ? "/mcp?view=configure" : "/mcp";
        using var initializeRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                    "protocolVersion":"2025-03-26","capabilities":{},
                    "clientInfo":{"name":"stock-client","version":"1"}}}
                """)
        };
        if (!useQuery)
        {
            initializeRequest.Headers.Add("X-Honua-Workflow-View", "configure");
        }

        using var initialized = await _client.SendAsync(initializeRequest);
        initialized.StatusCode.Should().Be(HttpStatusCode.OK);
        initialized.Headers.TryGetValues("Mcp-Session-Id", out var sessions).Should().BeTrue();
        using var listRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")
        };
        listRequest.Headers.Add("Mcp-Session-Id", sessions!.Single());
        if (!useQuery)
        {
            listRequest.Headers.Add("X-Honua-Workflow-View", "configure");
        }

        using var response = await _client.SendAsync(listRequest);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response);
        var result = document.RootElement.GetProperty("result");
        result.GetProperty("_meta").GetProperty("view").GetString().Should().Be("configure");
        result.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString())
            .Should().Contain("honua_admin_layer_publish");
    }

    private async Task<string> InitializeAndGetSessionIdAsync()
    {
        var response = await PostRpcAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":"2025-03-26",
                "capabilities":{},
                "clientInfo":{"name":"honua-tests","version":"1.0.0"}
            }}
            """);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.TryGetValues("Mcp-Session-Id", out var values).Should().BeTrue();
        return values!.Single();
    }

    private static StringContent JsonContent(string body)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);
        return content;
    }

    private Task<HttpResponseMessage> PostRpcAsync(string body, string? sessionId = null) =>
        PostRpcAsync(_client, body, sessionId);

    private static async Task<HttpResponseMessage> PostRpcAsync(
        HttpClient client, string body, string? sessionId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent(body)
        };
        if (sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }
}
