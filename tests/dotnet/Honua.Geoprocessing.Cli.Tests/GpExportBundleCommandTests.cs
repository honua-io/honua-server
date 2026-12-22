// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Geoprocessing.Diagnostics;
using Xunit;

namespace Honua.Geoprocessing.Cli.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GpExportBundleCommandTests : IDisposable
{
    private const string BundlePath = "/diagnostics/bundle";

    private const string BundleJson = """
        {
          "schemaVersion": "1.0",
          "contentClassification": "internal",
          "consent": { "redactionAcknowledged": false, "shareWithSupport": false },
          "envelopes": [ { "method": "GET", "normalizedPath": "/api/v1/jobs/{id}" } ]
        }
        """;

    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-gp-export-" + Guid.NewGuid().ToString("N"));

    public GpExportBundleCommandTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_MetadataOnly_RequestsNoInputDataAndWritesBundle()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--metadata-only", "--output", output, "--api-key", "ops-key"],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, BundleJson));

        result.Exit.Should().Be(0, result.Err);
        var request = result.Handler!.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be("POST");
        request.Path.Should().Be("/api/v1/admin/jobs/job-42/diagnostics/bundle");
        request.ApiKeyHeader.Should().Be("ops-key");
        using (var body = JsonDocument.Parse(request.Body!))
        {
            body.RootElement.GetProperty("includeInputData").GetBoolean().Should().BeFalse();
            body.RootElement.TryGetProperty("inputIds", out _).Should().BeFalse();
        }

        (await File.ReadAllTextAsync(output)).Should().Be(BundleJson);
        result.Out.Should().Contain("gp evidence  : absent").And.Contain("input data   : not included");
    }

    [Fact]
    public async Task RunAsync_NamedInputs_RequestsExactlyThoseInputs()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--input-id", "parcels", "--input-id", "zones", "--output", output, "--bearer", "token-1"],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, BundleJson));

        result.Exit.Should().Be(0, result.Err);
        var request = result.Handler!.Requests.Should().ContainSingle().Subject;
        request.AuthorizationHeader.Should().Be("Bearer token-1");
        request.ApiKeyHeader.Should().BeNull();
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("includeInputData").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("inputIds").EnumerateArray().Select(id => id.GetString())
            .Should().Equal("parcels", "zones");
    }

    [Fact]
    public void DescribeInputs_InputWithoutBytes_ReportsItUnavailableNotIncluded()
    {
        var export = new GpDiagnosticInputExport
        {
            Included =
            [
                new GpDiagnosticIncludedInput { Id = "parcels", ContentIncluded = true },
                new GpDiagnosticIncludedInput { Id = "zones", UnavailableReason = "resource reference" },
            ],
        };

        GpExportBundleCommand.DescribeInputs(export).Should().Equal(
            "input data   : parcels",
            "unavailable  : zones (resource reference)");
    }

    [Fact]
    public void DescribeInputs_NoInputExport_ReportsNotIncluded()
        => GpExportBundleCommand.DescribeInputs(null).Should().Equal("input data   : not included");

    [Theory]
    [InlineData("job-42")]
    [InlineData("job-42 --metadata-only --input-id parcels")]
    public void ParseOptions_InputChoiceMissingOrAmbiguous_Refuses(string commandLine)
    {
        var parse = () => GpExportBundleCommand.ParseOptions(commandLine.Split(' '));

        parse.Should().Throw<GpCliUsageException>().WithMessage("*--metadata-only*--input-id*");
    }

    [Fact]
    public async Task RunAsync_ServerRefusesInputExport_ReportsProblemAndWritesNothing()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--input-id", "parcels", "--output", output],
            handler => handler.Respond(
                BundlePath,
                HttpStatusCode.Forbidden,
                """{"title":"Forbidden","detail":"Input data export requires execute permission."}"""));

        result.Exit.Should().Be(1);
        result.Err.Should().Contain("403").And.Contain("Input data export requires execute permission.");
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_ResponseIsNotABundle_WritesNothing()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, "[]"));

        result.Exit.Should().Be(1);
        result.Err.Should().Contain("did not return a diagnostic bundle");
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_OutputExists_RefusesWithoutCallingServer()
    {
        var output = Path.Join(_root, "bundle.json");
        await File.WriteAllTextAsync(output, "keep");

        var result = await RunAsync(["job-42", "--metadata-only", "--output", output], _ => { });

        result.Exit.Should().Be(1);
        result.Handler.Should().BeNull();
        (await File.ReadAllTextAsync(output)).Should().Be("keep");
    }

    [Fact]
    public void DefaultOutputPath_UnsafeJobId_KeepsFileNameSafe()
        => GpExportBundleCommand.DefaultOutputPath("../job 7").Should().Be("job-___job_7-diagnostic-bundle.json");

    [Fact]
    public async Task RunAsync_OversizedContentLength_RefusesWithoutReadingBody()
    {
        var output = Path.Join(_root, "bundle.json");
        var bodyRead = false;
        using var outputWriter = new StringWriter();
        using var errorWriter = new StringWriter();
        using var handler = new DelegateHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new CountingHttpContent(
                    contentLength: GpDiagnosticBundleDocument.MaxDocumentBytes + 1L,
                    onRead: _ => bodyRead = true,
                    totalBytes: 1024),
            });

        HttpClient Factory(GpExportBundleOptions options) => new(handler) { BaseAddress = new Uri(options.Server) };

        var exit = await GpExportBundleCommand.RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            new GpExportBundleContext(Factory, outputWriter, errorWriter));

        exit.Should().Be(1);
        errorWriter.ToString().Should().Contain("size limit");
        bodyRead.Should().BeFalse();
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_OversizedStreamingResponse_StopsReadingAtLimitAndRefuses()
    {
        var output = Path.Join(_root, "bundle.json");
        long bytesPulled = 0;
        var limit = GpDiagnosticBundleDocument.MaxDocumentBytes;
        using var outputWriter = new StringWriter();
        using var errorWriter = new StringWriter();
        using var handler = new DelegateHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new CountingHttpContent(
                    contentLength: null,
                    onRead: count => bytesPulled += count,
                    totalBytes: limit + (10L * 1024 * 1024)),
            });

        HttpClient Factory(GpExportBundleOptions options) => new(handler) { BaseAddress = new Uri(options.Server) };

        var exit = await GpExportBundleCommand.RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            new GpExportBundleContext(Factory, outputWriter, errorWriter));

        exit.Should().Be(1);
        errorWriter.ToString().Should().Contain("size limit");
        bytesPulled.Should().BeLessThanOrEqualTo(limit + 81920L);
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_OversizedErrorResponse_ReadsBoundedPrefixAndRefuses()
    {
        var output = Path.Join(_root, "bundle.json");
        long bytesPulled = 0;
        using var outputWriter = new StringWriter();
        using var errorWriter = new StringWriter();
        using var handler = new DelegateHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new CountingHttpContent(
                    contentLength: null,
                    onRead: count => bytesPulled += count,
                    totalBytes: 2L * 1024 * 1024),
            });

        HttpClient Factory(GpExportBundleOptions options) => new(handler) { BaseAddress = new Uri(options.Server) };

        var exit = await GpExportBundleCommand.RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            new GpExportBundleContext(Factory, outputWriter, errorWriter));

        exit.Should().Be(1);
        errorWriter.ToString().Should().Contain("500").And.Contain("...");
        bytesPulled.Should().BeLessThanOrEqualTo((64 * 1024) + 81920L);
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_ResponseWithUtf8Bom_ParsesBundle()
    {
        var output = Path.Join(_root, "bundle.json");
        var bomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(BundleJson)).ToArray();
        using var outputWriter = new StringWriter();
        using var errorWriter = new StringWriter();
        using var handler = new DelegateHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bomBytes),
            });

        HttpClient Factory(GpExportBundleOptions options) => new(handler) { BaseAddress = new Uri(options.Server) };

        var exit = await GpExportBundleCommand.RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            new GpExportBundleContext(Factory, outputWriter, errorWriter));

        exit.Should().Be(0, errorWriter.ToString());
        (await File.ReadAllTextAsync(output)).Should().Be(BundleJson);
    }

    [Fact]
    public async Task RunAsync_BodyReadExceedsClientTimeout_RefusesWithTimeoutError()
    {
        var output = Path.Join(_root, "bundle.json");
        using var outputWriter = new StringWriter();
        using var errorWriter = new StringWriter();
        using var handler = new DelegateHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StallingHttpContent(),
            });

        HttpClient Factory(GpExportBundleOptions options) => new(handler)
        {
            BaseAddress = new Uri(options.Server),
            Timeout = TimeSpan.FromMilliseconds(100),
        };

        var exit = await GpExportBundleCommand.RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            new GpExportBundleContext(Factory, outputWriter, errorWriter));

        exit.Should().Be(1);
        errorWriter.ToString().Should().Contain("timed out");
        File.Exists(output).Should().BeFalse();
    }

    private sealed class StallingHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.Delay(Timeout.InfiniteTimeSpan);

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new StallingStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StallingStream : Stream
    {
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

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class CountingHttpContent(long? contentLength, Action<int> onRead, long totalBytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[8192];
            long written = 0;
            while (written < totalBytes)
            {
                var toWrite = (int)Math.Min(chunk.Length, totalBytes - written);
                onRead(toWrite);
                stream.Write(chunk, 0, toWrite);
                written += toWrite;
            }

            return Task.CompletedTask;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new CountingStream(totalBytes, onRead));

        protected override bool TryComputeLength(out long length)
        {
            if (contentLength.HasValue)
            {
                length = contentLength.Value;
                return true;
            }

            length = 0;
            return false;
        }
    }

    private sealed class CountingStream(long totalBytes, Action<int> onRead) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= totalBytes)
            {
                return 0;
            }

            var read = (int)Math.Min(count, totalBytes - _position);
            Array.Fill(buffer, (byte)'x', offset, read);
            _position += read;
            onRead(read);
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= totalBytes)
            {
                return ValueTask.FromResult(0);
            }

            var read = (int)Math.Min(buffer.Length, totalBytes - _position);
            buffer.Span[..read].Fill((byte)'x');
            _position += read;
            onRead(read);
            return ValueTask.FromResult(read);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<ExportResult> RunAsync(string[] args, Action<RecordingHttpMessageHandler> configure)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        RecordingHttpMessageHandler? handler = null;

        HttpClient Factory(GpExportBundleOptions options)
        {
            handler = new RecordingHttpMessageHandler();
            configure(handler);
            return new HttpClient(handler) { BaseAddress = new Uri(options.Server) };
        }

        var exit = await GpExportBundleCommand.RunAsync(args, new GpExportBundleContext(Factory, output, error));
        return new ExportResult { Exit = exit, Out = output.ToString(), Err = error.ToString(), Handler = handler };
    }

    private sealed record ExportResult
    {
        public required int Exit { get; init; }

        public required string Out { get; init; }

        public required string Err { get; init; }

        public RecordingHttpMessageHandler? Handler { get; init; }
    }
}
