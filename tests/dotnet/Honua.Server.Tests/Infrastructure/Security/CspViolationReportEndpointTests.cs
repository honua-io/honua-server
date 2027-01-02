// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Infrastructure.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Infrastructure.Security;

[Collection("Database")]
[Trait("Category", "Integration")]
[Trait("Component", "Security")]
[Trait("Feature", "CspViolationReporting")]
[Protocol(TestProtocols.Comprehensive)]
[Operation(Operations.Security)]
public sealed class CspViolationReportEndpointTests : IClassFixture<TestWebApplicationFactory>, IDisposable
{
    private static readonly string CspCategory = typeof(CspViolationReport).FullName!;
    private static readonly JsonSerializerOptions _kebabCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower
    };

    private readonly CspLogCapture _logs = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public CspViolationReportEndpointTests(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"Logging:LogLevel:{CspCategory}"] = "Debug"
                }));
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_logs));
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithValidReport_Returns204NoContent()
    {
        var report = CreateReport("https://evil.example.com/malicious.js");
        report.CspReport!.LineNumber = 42;
        report.CspReport.ColumnNumber = 15;
        var (response, entries) = await PostReportAsync(report);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0, response.Content.Headers.ContentLength);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4300);
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Contains("https://evil.example.com/malicious.js", logged.Message, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", logged.Message, StringComparison.Ordinal);
        Assert.Contains("https://app.example.com/page", logged.Message, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithEmptyBody_Returns204NoContent()
    {
        var (response, entries) = await PostRawAsync("", "application/json");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4302);
        Assert.Equal(LogLevel.Information, logged.Level);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithInvalidJson_Returns204NoContent()
    {
        var (response, entries) = await PostRawAsync("{ invalid json }", "application/json");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4304);
        Assert.Equal(LogLevel.Debug, logged.Level);
        Assert.DoesNotContain(entries, entry => entry.Level >= LogLevel.Error);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithMalformedReport_Returns204NoContent()
    {
        var json = JsonSerializer.Serialize(new { random = "data", not = "csp-report" });
        var (response, entries) = await PostRawAsync(json, "application/json");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4303);
        Assert.Equal(LogLevel.Warning, logged.Level);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithSuspiciousViolation_Returns204NoContent()
    {
        var report = CreateReport("javascript:void(0)");
        report.CspReport!.SourceFile = "javascript:eval(malicious_code)";
        report.CspReport.LineNumber = 1;
        report.CspReport.ColumnNumber = 1;
        var (response, entries) = await PostReportAsync(report);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(entries, entry => entry.EventId.Id == 4300 && entry.Level == LogLevel.Warning);
        var suspicious = Assert.Single(entries, entry => entry.EventId.Id == 4301);
        Assert.Equal(LogLevel.Information, suspicious.Level);
        Assert.Contains("javascript:void(0)", suspicious.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(entries, entry => entry.Level >= LogLevel.Error);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithCompleteViolationData_Returns204NoContent()
    {
        var report = new CspViolationReport
        {
            CspReport = new CspViolationDetails
            {
                BlockedUri = "https://untrusted.cdn.com/library.js",
                ViolatedDirective = "script-src",
                OriginalPolicy = "default-src 'self'; script-src 'self' https://trusted.cdn.com",
                DocumentUri = "https://app.example.com/dashboard",
                SourceFile = "https://app.example.com/dashboard",
                LineNumber = 125,
                ColumnNumber = 34,
                EffectiveDirective = "script-src",
                Sample = "https://untrusted.cdn.com/library.js",
                StatusCode = 200
            }
        };

        var (response, entries) = await PostReportAsync(report);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4300);
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Contains("https://untrusted.cdn.com/library.js", logged.Message, StringComparison.Ordinal);
        Assert.Contains("https://app.example.com/dashboard", logged.Message, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithXForwardedForHeader_IgnoresUnvalidatedForwardedIp()
    {
        var report = CreateReport("https://evil.example.com/script.js");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/csp-violation-report")
        {
            Content = new StringContent(JsonSerializer.Serialize(report, _kebabCaseJsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Forwarded-For", "192.168.1.100, 10.0.0.1");

        var (response, entries) = await SendAndCaptureAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4300);
        Assert.Contains("Client IP: unknown", logged.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.100", logged.Message, StringComparison.Ordinal);
    }

    [IntegrationTheory]
    [InlineData("https://chrome-extension://abcdef/script.js")]
    [InlineData("moz-extension://12345/content.js")]
    [InlineData("data:text/html,<script>alert('xss')</script>")]
    [InlineData("javascript:alert('xss')")]
    [InlineData("vbscript:msgbox('xss')")]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithSuspiciousUris_Returns204NoContent(string blockedUri)
    {
        var (response, entries) = await PostReportAsync(CreateReport(blockedUri));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var suspicious = Assert.Single(entries, entry => entry.EventId.Id == 4301);
        Assert.Equal(LogLevel.Information, suspicious.Level);
        Assert.Contains(blockedUri, suspicious.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(entries, entry => entry.Level >= LogLevel.Error);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithoutAuthentication_AcceptsAnonymousRequests()
    {
        var report = CreateReport("https://blocked.example.com/resource");
        report.CspReport!.ViolatedDirective = "img-src 'self'";
        var (response, entries) = await PostReportAsync(report);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(entries, entry => entry.EventId.Id == 4300 && entry.Message.Contains("img-src 'self'", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithLargeReport_Returns204NoContent()
    {
        var blockedUri = "https://example.com/" + new string('x', 1000);
        var report = new CspViolationReport
        {
            CspReport = new CspViolationDetails
            {
                BlockedUri = blockedUri,
                ViolatedDirective = "script-src 'self'",
                OriginalPolicy = "default-src 'self'; script-src 'self' " + new string('x', 500),
                DocumentUri = "https://app.example.com/page",
                Sample = new string('x', 200)
            }
        };

        var (response, entries) = await PostReportAsync(report);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4300);
        Assert.DoesNotContain(blockedUri, logged.Message, StringComparison.Ordinal);
        Assert.Contains(blockedUri[..512], logged.Message, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithIncorrectContentType_Returns204NoContent()
    {
        var json = JsonSerializer.Serialize(CreateReport("https://blocked.example.com/script.js"), _kebabCaseJsonOptions);
        var (response, entries) = await PostRawAsync(json, "application/csp-report");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(entries, entry => entry.EventId.Id == 4300 && entry.Message.Contains("https://blocked.example.com/script.js", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WithPayloadExceedingLimit_Returns204NoContent()
    {
        var (response, entries) = await PostReportAsync(CreateReport("https://example.com/" + new string('x', 70000)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var logged = Assert.Single(entries, entry => entry.EventId.Id == 4306);
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.DoesNotContain(entries, entry => entry.EventId.Id == 4300);
    }

    [UnitTest]
    public async Task CspViolationReport_WhenRequestAborted_Returns204WithoutErrorLog()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var capture = new CspLogCapture();
        var logger = capture.CreateLogger(CspCategory);
        var context = new DefaultHttpContext { RequestAborted = cts.Token };
        context.Request.ContentType = "application/json";
        context.Request.Body = new AbortingReadStream();

        var result = await CspViolationReportEndpoint.HandleCspViolationReport(context.Request, logger, context);

        Assert.IsType<NoContent>(result);
        Assert.DoesNotContain(capture.Snapshot(), entry => entry.Level >= LogLevel.Error || entry.EventId.Id == 4305);
    }

    [IntegrationTest]
    [Endpoint("POST /csp-violation-report")]
    public async Task CspViolationReport_WhenLimitExceeded_ThrottlesByClientAddress()
    {
        using var throttledFactory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RateLimiting:Throttles:CspViolationReportPerMinute"] = "2"
                }));
            builder.ConfigureServices(services =>
                services.AddTransient<IStartupFilter, RemoteIpHeaderStartupFilter>());
        });
        using var client = throttledFactory.CreateClient();

        var first = await SendFromIpAsync(client, "198.51.100.241");
        var second = await SendFromIpAsync(client, "198.51.100.241");
        var third = await SendFromIpAsync(client, "198.51.100.241");
        var otherClient = await SendFromIpAsync(client, "198.51.100.242");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.NotEmpty(third.Headers.RetryAfter?.ToString() ?? string.Empty);
        var body = await third.Content.ReadAsStringAsync();
        Assert.Contains("csp violation report throttle", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NoContent, otherClient.StatusCode);
    }

    private static CspViolationReport CreateReport(string blockedUri) => new()
    {
        CspReport = new CspViolationDetails
        {
            BlockedUri = blockedUri,
            ViolatedDirective = "script-src 'self'",
            OriginalPolicy = "default-src 'self'; script-src 'self'",
            DocumentUri = "https://app.example.com/page",
            SourceFile = "https://app.example.com/page"
        }
    };

    private Task<(HttpResponseMessage Response, CspLogEntry[] Entries)> PostReportAsync(CspViolationReport report)
        => PostRawAsync(JsonSerializer.Serialize(report, _kebabCaseJsonOptions), "application/json");

    private async Task<(HttpResponseMessage Response, CspLogEntry[] Entries)> PostRawAsync(string body, string mediaType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/csp-violation-report")
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
        return await SendAndCaptureAsync(request);
    }

    private async Task<(HttpResponseMessage Response, CspLogEntry[] Entries)> SendAndCaptureAsync(HttpRequestMessage request)
    {
        _logs.Clear();
        var response = await _client.SendAsync(request);
        return (response, _logs.Snapshot());
    }

    private static async Task<HttpResponseMessage> SendFromIpAsync(HttpClient client, string ipAddress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/csp-violation-report")
        {
            Content = new StringContent(JsonSerializer.Serialize(CreateReport("https://blocked.example.com/a.js"), _kebabCaseJsonOptions), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Test-Remote-Ip", ipAddress);
        return await client.SendAsync(request);
    }

    private sealed class RemoteIpHeaderStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var ip) &&
                    IPAddress.TryParse(ip.ToString(), out var parsed))
                {
                    context.Connection.RemoteIpAddress = parsed;
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class AbortingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new OperationCanceledException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new OperationCanceledException(cancellationToken));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record CspLogEntry(EventId EventId, LogLevel Level, string Message);

    private sealed class CspLogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<CspLogEntry> _entries = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Clear() => _entries.Clear();
        public CspLogEntry[] Snapshot() => [.. _entries];
        public void Dispose() { }

        private sealed class Logger(CspLogCapture owner, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (string.Equals(categoryName, CspCategory, StringComparison.Ordinal))
                {
                    owner._entries.Enqueue(new CspLogEntry(eventId, logLevel, formatter(state, exception)));
                }
            }
        }
    }
}
