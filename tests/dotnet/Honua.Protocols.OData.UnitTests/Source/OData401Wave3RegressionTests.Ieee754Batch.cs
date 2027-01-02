// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.OData;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    private const string Ieee754Accept = "application/json;IEEE754Compatible=true";

    [UnitTheory]
    [InlineData("""{"id":"r1","method":"GET","url":"Features(LayerId=1,ObjectId=9007199254740993)"}""")]
    [InlineData("""{"id":"r1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"name":"alpha"}}""")]
    public async Task Ieee754Compatible_JsonBatchAccept_AppliesToPartsWithoutTheirOwn(string part)
    {
        var (response, contentType) = await ExecuteBatchPartAsync(part, Ieee754Accept);
        using var _ = response;

        contentType.Should().Contain("IEEE754Compatible=true");
        var item = response.RootElement.GetProperty("responses")[0];
        AssertFeatureRowEncodedAsStrings(item.GetProperty("body"));
        DeclaredContentType(item).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"id":"r1","method":"GET","url":"Features(LayerId=1,ObjectId=9007199254740993)","headers":{"accept":"application/json;IEEE754Compatible=true"}}""")]
    [InlineData("""{"id":"r1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json","accept":"application/json;IEEE754Compatible=true"},"body":{"name":"alpha"}}""")]
    public async Task Ieee754Compatible_BatchPartAccept_DeclaresItsEncodingOnThePart(string part)
    {
        var (response, contentType) = await ExecuteBatchPartAsync(part, "application/json");
        using var _ = response;

        contentType.Should().NotContain("IEEE754Compatible");
        var item = response.RootElement.GetProperty("responses")[0];
        AssertFeatureRowEncodedAsStrings(item.GetProperty("body"));
        DeclaredContentType(item).Should().Contain("IEEE754Compatible=true");
    }

    [UnitTest]
    public async Task Ieee754Compatible_BatchPartAcceptingPlainJson_KeepsNumbersAndSaysSo()
    {
        const string part = """
            {"id":"r1","method":"GET","url":"Features(LayerId=1,ObjectId=9007199254740993)","headers":{"accept":"application/json"}}
            """;

        var (response, _) = await ExecuteBatchPartAsync(part, Ieee754Accept);
        using var disposable = response;

        var item = response.RootElement.GetProperty("responses")[0];
        item.GetProperty("body").GetProperty("big").ValueKind.Should().Be(JsonValueKind.Number);
        DeclaredContentType(item).Should().StartWith("application/json").And.NotContain("IEEE754Compatible");
    }

    [UnitTest]
    public async Task Ieee754Compatible_MultipartBatchPart_WritesOneContentTypeThatDeclaresTheEncoding()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        const string multipart =
            "--b1\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n" +
            "GET Features(LayerId=1,ObjectId=9007199254740993) HTTP/1.1\r\nAccept: " + Ieee754Accept + "\r\n\r\n\r\n--b1--\r\n";
        var context = CreateBatchContext(scope.ServiceProvider, (multipart, "multipart/mixed;boundary=b1"), "multipart/mixed");

        var body = await ExecuteBatchAsync(scope.ServiceProvider, context);

        body.Should().Contain("\"big\":\"9007199254740993\"");
        body.Split("Content-Type: application/json").Should().HaveCount(2, body);
        body.Should().MatchRegex("Content-Type: application/json[^\r\n]*;IEEE754Compatible=true");
    }

    private static async Task<(JsonDocument Response, string? ContentType)> ExecuteBatchPartAsync(string part, string accept)
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var context = CreateBatchContext(
            scope.ServiceProvider, ($$"""{"requests":[{{part}}]}""", "application/json"), accept);

        var body = await ExecuteBatchAsync(scope.ServiceProvider, context);

        return (JsonDocument.Parse(body), context.Response.ContentType);
    }

    private static DefaultHttpContext CreateBatchContext(
        IServiceProvider provider,
        (string Content, string ContentType) payload,
        string accept)
    {
        var context = CreateIeee754HttpContext(provider, "/odata/$batch");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"));
        context.Request.Method = HttpMethods.Post;
        context.Request.Headers.Accept = accept;
        context.Request.ContentType = payload.ContentType;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload.Content));
        return context;
    }

    private static async Task<string> ExecuteBatchAsync(IServiceProvider provider, HttpContext context)
    {
        var result = await provider.GetRequiredService<ODataBatchOperationHandler>().HandleBatchRequestAsync(context);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        return body;
    }

    private static string? DeclaredContentType(JsonElement item)
        => item.TryGetProperty("headers", out var headers)
            && headers.ValueKind == JsonValueKind.Object
            && headers.TryGetProperty("Content-Type", out var contentType)
            ? contentType.GetString()
            : null;
}
