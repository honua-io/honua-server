// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

public sealed class PooledResponseBufferTests
{
    private const string GmlMediaType = "application/gml+xml; version=3.2";

    public static TheoryData<string> SerializerProfiles => new() { "default", "indented", "relaxed", "camel" };

    [UnitTest]
    public void PooledByteBuffer_StreamAndBufferWriterWritesAcrossGrowth_KeepEveryByteInOrder()
    {
        var expected = Enumerable.Range(0, 70_000).Select(index => (byte)(index % 251)).ToArray();
        using var buffer = new PooledByteBuffer(initialCapacity: 64);

        buffer.Write(expected, 0, 30_000);
        var span = buffer.GetSpan(20_000);
        expected.AsSpan(30_000, 20_000).CopyTo(span);
        buffer.Advance(20_000);
        buffer.WriteByte(expected[50_000]);
        buffer.Write(expected.AsSpan(50_001));

        buffer.Length.Should().Be(expected.Length);
        buffer.WrittenSpan.ToArray().Should().Equal(expected);
    }

    [UnitTest]
    public void PooledByteBuffer_CustomPool_ReturnsEachRentalOnceOnGrowthAndDispose()
    {
        var pool = Substitute.For<ArrayPool<byte>>();
        var first = new byte[16];
        var second = new byte[32];
        pool.Rent(16).Returns(first);
        pool.Rent(32).Returns(second);

        var buffer = new PooledByteBuffer(initialCapacity: 16, pool: pool);
        buffer.WriteByte(42);
        buffer.Write(new byte[16]);
        buffer.WrittenSpan[0].Should().Be(42);
        pool.Received(1).Return(first);
        pool.DidNotReceive().Return(second);

        buffer.Dispose();
        buffer.Dispose();
        pool.Received(1).Return(first);
        pool.Received(1).Return(second);
    }

    [UnitTest]
    public void PooledByteBuffer_GrowthBeyondCapacityHint_PreservesContents()
    {
        var pool = Substitute.For<ArrayPool<byte>>();
        pool.Rent(Arg.Any<int>()).Returns(call => new byte[call.Arg<int>()]);
        using var buffer = new PooledByteBuffer(pool, initialCapacity: 16, capacityHint: 33);
        var expected = Enumerable.Range(0, 80).Select(index => (byte)index).ToArray();

        buffer.Write(expected.AsSpan(0, 17));
        pool.Received(1).Rent(33);
        buffer.Write(expected.AsSpan(17));

        buffer.WrittenSpan.ToArray().Should().Equal(expected);
    }

    [UnitTest]
    public void PooledByteBuffer_AfterDispose_RefusesWrites()
    {
        var buffer = new PooledByteBuffer();
        buffer.Dispose();

        var write = () => buffer.WriteByte(1);

        write.Should().Throw<ObjectDisposedException>();
    }

    [UnitTheory]
    [MemberData(nameof(SerializerProfiles))]
    public void ETagJsonPayload_MatchesSerializeToUtf8Bytes(string profile)
    {
        var options = CreateOptions(profile);
        var value = CreateLargeValue();
        var typeInfo = options.GetTypeInfo(value.GetType());

        using var payload = ETagJsonPayload.Serialize(value, typeInfo);

        payload.WrittenSpan.ToArray().Should().Equal(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
    }

    [UnitTest]
    public async Task PooledUtf8ContentResult_WritesTheSameResponseAsResultsContent()
    {
        var text = CreateXmlText();
        var expected = await ExecuteAsync(Results.Content(text, GmlMediaType, Encoding.UTF8));

        using var buffer = new PooledByteBuffer(initialCapacity: 128);
        var actual = await ExecuteAsync(CreatePooledResult(buffer, text));

        actual.ContentType.Should().Be(expected.ContentType);
        actual.ContentLength.Should().Be(expected.ContentLength);
        actual.Body.Should().Equal(expected.Body);
    }

    [UnitTest]
    public async Task PooledUtf8ContentResult_RequestAbortedDuringWrite_CancelsAndReleasesBuffer()
    {
        using var request = new CancellationTokenSource();
        using var body = new AbortOnWriteStream(request);
        var context = new DefaultHttpContext { RequestAborted = request.Token };
        context.Response.Body = body;
        using var buffer = new PooledByteBuffer();
        var result = CreatePooledResult(buffer, "<FeatureCollection/>");

        var execute = () => result.ExecuteAsync(context);

        await execute.Should().ThrowAsync<OperationCanceledException>();
        body.Length.Should().Be(0);
        buffer.CanWrite.Should().BeFalse();
    }

    private sealed class AbortOnWriteStream(CancellationTokenSource request) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            request.Cancel();
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [UnitTest]
    public async Task SharedResponseETag_PooledContent_GetsTheContentResultETag()
    {
        var text = CreateXmlText();
        var expected = await ExecuteWithSharedETagAsync(Results.Content(text, GmlMediaType, Encoding.UTF8));

        using var buffer = new PooledByteBuffer(initialCapacity: 128);
        var actual = await ExecuteWithSharedETagAsync(CreatePooledResult(buffer, text));

        actual.ETag.Should().NotBeNullOrEmpty().And.Be(expected.ETag);
        actual.Body.Should().Equal(expected.Body);
    }

    [UnitTest]
    public async Task PooledTextBuilder_ToUtf8Result_MatchesResultsContentWithoutCharset()
    {
        var builder = CreateChunkedText();
        var expected = await ExecuteAsync(Results.Content(builder.ToString(), "text/xml"));

        var actual = await ExecuteAsync(PooledTextBuilder.ToUtf8Result(builder, "text/xml"));

        actual.ContentType.Should().Be(expected.ContentType);
        actual.ContentLength.Should().Be(expected.ContentLength);
        actual.Body.Should().Equal(expected.Body);
    }

    [UnitTest]
    public async Task PooledTextBuilder_ToUtf8Result_MatchesResultsContentWithUtf8Charset()
    {
        const string mediaType = "application/vnd.ogc.wms_xml";
        var builder = CreateChunkedText();
        var expected = await ExecuteAsync(Results.Content(builder.ToString(), mediaType, Encoding.UTF8));

        var actual = await ExecuteAsync(
            PooledTextBuilder.ToUtf8Result(builder, PooledUtf8ContentResult.WithUtf8Charset(mediaType)));

        actual.ContentType.Should().Be("application/vnd.ogc.wms_xml; charset=utf-8");
        actual.ContentType.Should().Be(expected.ContentType);
        actual.ContentLength.Should().Be(expected.ContentLength);
        actual.Body.Should().Equal(expected.Body);
    }

    [UnitTest]
    public void PooledTextBuilder_EncodeUtf8_MatchesEncodingGetBytesAcrossChunkBoundaries()
    {
        var builder = CreateChunkedText();
        using var buffer = new PooledByteBuffer(initialCapacity: 16);

        PooledTextBuilder.EncodeUtf8(builder, buffer);

        buffer.WrittenSpan.ToArray().Should().Equal(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    // One character per append into a one-character builder, so the text spans many chunks and the opening
    // surrogate pair is split between the first two. It also holds a lone low surrogate and ends on a lone high
    // surrogate, which UTF-8 encodes as U+FFFD.
    private static StringBuilder CreateChunkedText()
    {
        var builder = new StringBuilder(capacity: 1);
        var text = "\uD834\uDD1E" + CreateXmlText() + " 😀 lone \uDC00 end \uD83D";
        foreach (var character in text)
        {
            builder.Append(character);
        }

        return builder;
    }

    [UnitTest]
    public async Task SharedResponseETag_PooledContentNotModified_ReturnsTheBufferToThePool()
    {
        var text = CreateXmlText();
        using var first = new PooledByteBuffer(initialCapacity: 128);
        var etag = (await ExecuteWithSharedETagAsync(CreatePooledResult(first, text))).ETag;

        using var buffer = new PooledByteBuffer(initialCapacity: 128);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Headers.IfNoneMatch = etag;
        context.RequestServices = new ServiceCollection().AddLogging()
            .AddSingleton<IETagService, ETagService>().BuildServiceProvider();

        var conditional = (IResult)(await SharedResponseETag.ApplyAsync(context, CreatePooledResult(buffer, text)))!;
        await conditional.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status304NotModified);
        buffer.CanWrite.Should().BeFalse();
    }

    // The test owns the buffer; the result also disposes it when executed, and Dispose is idempotent.
    private static PooledUtf8ContentResult CreatePooledResult(PooledByteBuffer buffer, string text)
    {
        buffer.Write(Encoding.UTF8.GetBytes(text));
        return new PooledUtf8ContentResult(buffer, PooledUtf8ContentResult.WithUtf8Charset(GmlMediaType));
    }

    private static async Task<(string? ContentType, long? ContentLength, byte[] Body)> ExecuteAsync(IResult result)
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();

        await result.ExecuteAsync(context);

        return (context.Response.ContentType, context.Response.ContentLength, body.ToArray());
    }

    private static async Task<(string? ETag, byte[] Body)> ExecuteWithSharedETagAsync(IResult result)
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = body;
        context.RequestServices = new ServiceCollection().AddLogging()
            .AddSingleton<IETagService, ETagService>().BuildServiceProvider();

        var conditional = (IResult)(await SharedResponseETag.ApplyAsync(context, result))!;
        await conditional.ExecuteAsync(context);

        return (context.Response.Headers[HeaderNames.ETag].ToString(), body.ToArray());
    }

    private static string CreateXmlText()
    {
        var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<wfs:FeatureCollection>");
        for (var index = 0; index < 400; index++)
        {
            text.Append("\n  <wfs:member><name>Höhe ").Append(index).Append(" — ✓ &amp; 東京</name></wfs:member>");
        }

        return text.Append("\n</wfs:FeatureCollection>").ToString();
    }

    private static Dictionary<string, object?> CreateLargeValue() => new()
    {
        ["type"] = "FeatureCollection",
        ["title"] = "Höhe <tag> & \"quote\" 東京",
        ["features"] = Enumerable.Range(0, 600)
            .Select(index => new Dictionary<string, object?>
            {
                ["Id"] = index,
                ["Name"] = $"feature {index} é",
                ["Value"] = index * 0.5,
                ["Tags"] = new[] { "a", "b" },
            })
            .ToList(),
    };

    private static JsonSerializerOptions CreateOptions(string profile)
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        switch (profile)
        {
            case "indented":
                options.WriteIndented = true;
                options.IndentCharacter = '\t';
                options.IndentSize = 1;
                options.NewLine = "\n";
                break;
            case "relaxed":
                options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
                break;
            case "camel":
                options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
                break;
        }

        return options;
    }
}
