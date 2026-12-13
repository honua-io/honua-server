// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpBearerAuthenticationTests
{
    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ChunkedBodyWithRefusedApiKey_Returns401EchoingRequestId()
    {
        const string body = """{"jsonrpc":"2.0","id":"chunked-call","method":"tools/list"}""";
        using var request = BuildRpc(body, sessionId: null, bearer: null, apiKey: "hnua_unknown-key");
        request.Content = await UnknownLengthContentAsync(body);

        using var response = await _client.SendAsync(request);

        var (_, requestId) = await AssertRejectedApiKeyAsync(response);
        requestId.Should().Be("chunked-call", "a body without Content-Length still names the pending request");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ChunkedBodyOverProbeLimitWithRefusedApiKey_Returns401WithNullId()
    {
        var padding = new string('x', 64 * 1024);
        var body = $$$"""{"jsonrpc":"2.0","id":"oversized-call","method":"tools/list","params":{"padding":"{{{padding}}}"}}""";
        using var request = BuildRpc(body, sessionId: null, bearer: null, apiKey: "hnua_unknown-key");
        request.Content = await UnknownLengthContentAsync(body);

        using var response = await _client.SendAsync(request);

        var (_, requestId) = await AssertRejectedApiKeyAsync(response);
        requestId.Should().BeNull("the probe never reads past its limit");
    }

    [IntegrationTest]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task Post_ValidBearerWithRefusedApiKey_Returns401()
    {
        var token = CreateToken("operator-123");
        const string toolsList = """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""";

        using var bearerOnly = BuildRpc(toolsList, sessionId: null, bearer: token);
        using var bearerOnlyResponse = await _client.SendAsync(bearerOnly);
        bearerOnlyResponse.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, "the bearer alone is valid");

        using var withRefusedKey = BuildRpc(toolsList, sessionId: null, bearer: token, apiKey: "hnua_unknown-key");
        using var response = await _client.SendAsync(withRefusedKey);

        await AssertRejectedApiKeyAsync(response);
    }

    // A non-seekable body has no known length, so it goes out chunked, without Content-Length.
    private static async Task<HttpContent> UnknownLengthContentAsync(string body)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(body));
        await pipe.Writer.CompleteAsync();
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);
        return content;
    }
}
