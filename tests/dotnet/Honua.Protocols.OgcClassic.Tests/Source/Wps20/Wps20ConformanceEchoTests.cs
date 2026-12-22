// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.Ogc.Classic.Wps20;

public sealed class Wps20ConformanceEchoTests
{
    [UnitTest]
    public async Task ResolveInputAsync_SlowBodyAfterHeaders_ThrowsTranslatedTimeout()
    {
        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options
        {
            EnableConformanceEcho = true,
            ConformanceReferenceAllowedHosts = ["example.test"]
        });
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowBodyStream())
        };
        using var echo = new Wps20ConformanceEcho(
            options,
            environment,
            static (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            _ => new StaticResponseHandler(response),
            TimeSpan.FromMilliseconds(100));

        var action = () => echo.ResolveInputAsync(
            new EchoInput("literalInput", EchoValueKind.Reference, "https://example.test/value", "text/plain"),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<Wps20EchoException>();
        exception.Which.Message.Should().Be("Reference input retrieval timed out.");
    }

    [UnitTest]
    public async Task ConnectPinnedAsync_CancellationDisposesCurrentSocket()
    {
        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options
        {
            EnableConformanceEcho = true,
            ConformanceReferenceAllowedHosts = ["example.test"]
        });
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var echo = new Wps20ConformanceEcho(options, environment);

        var action = () => echo.ResolveInputAsync(
            new EchoInput("literalInput", EchoValueKind.Reference, "https://example.test/value", "text/plain"),
            cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    // XML media types remain safe in HTTP responses because CreateSafeContentResult emits Content-Disposition: attachment and nosniff.
    [UnitTheory]
    [InlineData(null, "text/plain")]
    [InlineData("", "text/plain")]
    [InlineData("text/plain", "text/plain")]
    [InlineData("TEXT/PLAIN; charset=utf-8", "text/plain")]
    [InlineData("application/xml", "application/xml")]
    [InlineData("text/xml", "text/xml")]
    [InlineData("application/json", "application/json")]
    [InlineData("application/geo+json", "application/geo+json")]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData("text/html; charset=utf-8", "application/octet-stream")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("application/xhtml+xml", "application/octet-stream")]
    [InlineData("text/javascript", "application/octet-stream")]
    [InlineData("not a valid media type", "application/octet-stream")]
    public void ResolveSafeResponseMediaType_AllowlistsExpectedResponseMediaTypes(string? input, string expected)
    {
        Wps20ConformanceEcho.ResolveSafeResponseMediaType(input).Should().Be(expected);
    }

    [UnitTest]
    public async Task CreateSafeContentResult_RemoteDisallowedMediaType_ServesOctetStreamAttachment()
    {
        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options
        {
            EnableConformanceEcho = true,
            ConformanceReferenceAllowedHosts = ["example.test"]
        });
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("payload", System.Text.Encoding.UTF8, "text/html")
        };
        using var echo = new Wps20ConformanceEcho(
            options,
            environment,
            static (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            _ => new StaticResponseHandler(response),
            TimeSpan.FromSeconds(5));

        var resolved = await echo.ResolveInputAsync(
            new EchoInput("literalInput", EchoValueKind.Reference, "https://example.test/value", "text/plain"),
            CancellationToken.None);

        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            RequestServices = services
        };
        httpContext.Response.Body = new MemoryStream();
        var result = Wps20ConformanceEcho.CreateSafeContentResult(httpContext, resolved);
        await result.ExecuteAsync(httpContext);

        httpContext.Response.ContentType.Should().Be("application/octet-stream");
        httpContext.Response.Headers.ContentDisposition.ToString().Should().Be("attachment");
        httpContext.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
    }

    private sealed class StaticResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }

    private sealed class SlowBodyStream : Stream
    {
        private int _readCount;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ReadCoreAsync(buffer, cancellationToken);

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _readCount) == 1)
            {
                buffer.Span[0] = (byte)'x';
                return 1;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
