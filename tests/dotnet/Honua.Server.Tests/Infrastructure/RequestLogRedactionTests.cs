// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Honua.Infrastructure.Logging;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Xunit;

namespace Honua.Server.Tests.Infrastructure;

[Trait("Tier", "Fast")]
public sealed class RequestLogRedactionTests
{
    [UnitTest]
    public void Enrich_KeepsUnchangedValuesAndRedactsTheRest()
    {
        var path = new ScalarValue("/rest/services/demo/FeatureServer/0/query");
        var status = new ScalarValue(200);
        var logEvent = new LogEvent(DateTimeOffset.UnixEpoch, LogEventLevel.Information, null, MessageTemplate.Empty,
        [
            new LogEventProperty("RequestPath", path),
            new LogEventProperty("StatusCode", status),
            new LogEventProperty("QueryString", new ScalarValue("?where=1=1")),
            new LogEventProperty("ApiKey", new ScalarValue("secret-marker")),
            new LogEventProperty("RequestUrl", new ScalarValue("/x?token=t-marker&f=json")),
        ]);

        new RequestLogRedaction().Enrich(logEvent, null!);

        Assert.Same(path, logEvent.Properties["RequestPath"]);
        Assert.Same(status, logEvent.Properties["StatusCode"]);
        Assert.Equal("\"[REDACTED]\"", logEvent.Properties["QueryString"].ToString());
        Assert.Equal("\"[REDACTED]\"", logEvent.Properties["ApiKey"].ToString());
        Assert.Equal("\"/x?token=[REDACTED]&f=json\"", logEvent.Properties["RequestUrl"].ToString());
    }

    [UnitTest]
    public void Enrich_UriValue_RedactsCredentialParameters()
    {
        var plain = new ScalarValue(new Uri("https://storage.example.com/data.parquet?f=json"));
        var logEvent = new LogEvent(DateTimeOffset.UnixEpoch, LogEventLevel.Information, null, MessageTemplate.Empty,
        [
            new LogEventProperty("Source", new ScalarValue(new Uri("https://storage.example.com/data.parquet?sig=s-marker&f=json"))),
            new LogEventProperty("Plain", plain),
        ]);

        new RequestLogRedaction().Enrich(logEvent, null!);

        Assert.Equal("\"https://storage.example.com/data.parquet?sig=[REDACTED]&f=json\"", logEvent.Properties["Source"].ToString());
        Assert.Same(plain, logEvent.Properties["Plain"]);
    }

    [Theory]
    [InlineData("/rest/services/demo/FeatureServer/0/query", "GET")]
    [InlineData("/api/v1/console/share/link/path-marker", "GET")]
    [InlineData("/api/v1/console/share/embed/path-marker/redeem", "POST")]
    [InlineData("/api/v1/attachments/downloads/path-marker", "GET")]
    [InlineData("/wps/conformance/results/path-marker", "GET")]
    public async Task ProductionDiagnostics_RedactsCredentialsBeforeSinksAndProviders(string path, string method)
    {
        var sink = new CaptureSink();
        var provider = new CaptureProvider();
        using var host = await new HostBuilder()
            .UseEnvironment("Production")
            .ConfigureLogging(logging => logging.AddProvider(provider))
            .UseSerilog((_, configuration) => configuration
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .ConfigureHonuaRequestDiagnostics()
                .WriteTo.Sink(sink), preserveStaticLogger: true, writeToProviders: true)
            .ConfigureWebHost(web => web.UseTestServer().Configure(app =>
            {
                app.UseSerilogRequestLogging(options =>
                {
                    options.Logger = app.ApplicationServices.GetRequiredService<Serilog.ILogger>();
                    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
                });
                app.Run(context =>
                {
                    Assert.Equal(path, context.Request.Path.Value);
                    Assert.Equal("query-marker", context.Request.Query["token"].ToString());
                    Assert.Equal("Bearer header-marker", context.Request.Headers.Authorization.ToString());
                    return context.Response.WriteAsync("ok");
                });
            }))
            .StartAsync();
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method),
            path + "?token=query-marker&where=email%3Dfilter-marker");
        request.Headers.Add("Authorization", "Bearer header-marker");
        request.Headers.Add("X-Api-Key", "key-marker");
        request.Headers.Add("Cookie", "session=cookie-marker");
        using var response = await client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        // TestHost completes the response body - which is what releases SendAsync - before it disposes
        // the HttpContext, and the hosting "Request finished" event is written during that disposal.
        // TestServer.StopAsync drains nothing, so wait for the request-scoped events here. The
        // forwarded provider sink is registered ahead of this sink, so it has already seen whatever
        // this sink captured.
        await sink.WaitForEventsAsync(TimeSpan.FromSeconds(30), "Request starting", "Request finished", "HTTP");
        await host.StopAsync();

        Assert.Contains(sink.Events, e => e.MessageTemplate.Text.StartsWith("Request starting", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e => e.MessageTemplate.Text.StartsWith("Request finished", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e => e.MessageTemplate.Text.StartsWith("HTTP", StringComparison.Ordinal));
        var rendered = string.Join('\n', sink.Events.Select(e => e.RenderMessage(CultureInfo.InvariantCulture) + string.Join(' ', e.Properties.Values)));
        using var json = new StringWriter(CultureInfo.InvariantCulture);
        var formatter = new CompactJsonFormatter();
        foreach (var entry in sink.Events)
        {
            formatter.Format(entry, json);
        }
        var forwarded = string.Join('\n', provider.Messages);
        var safePathPrefix = path.Split("path-marker", StringSplitOptions.None)[0];
        Assert.Contains(safePathPrefix, rendered, StringComparison.Ordinal);
        Assert.Contains(safePathPrefix, forwarded, StringComparison.Ordinal);
        foreach (var marker in new[] { "query-marker", "filter-marker", "header-marker", "key-marker", "cookie-marker", "path-marker" })
        {
            Assert.DoesNotContain(marker, rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, forwarded, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, json.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("token")]
    [InlineData("ACCESS_TOKEN")]
    [InlineData("api%5Fkey")]
    [InlineData("password")]
    [InlineData("client_secret")]
    [InlineData("customSigningKey")]
    [InlineData("vendorToken")]
    [InlineData("vendorSecret")]
    [InlineData("sig")]
    public void StructuredProperties_RedactCredentialQueryParameters(string parameter)
    {
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().ConfigureHonuaRequestDiagnostics().WriteTo.Sink(sink).CreateLogger();
        logger.Information("Request {Url} {CorrelationId}", $"https://example.test/query?f=json&{parameter}=synthetic-marker&count=1", "safe-correlation");
        var entry = Assert.Single(sink.Events);
        Assert.DoesNotContain("synthetic-marker", entry.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", string.Join(' ', entry.Properties.Values), StringComparison.Ordinal);
        Assert.Contains("safe-correlation", entry.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("f=json", entry.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("X-Esri-Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("X-Api-Key")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("CustomSecret")]
    [InlineData("X-Honua-Approval-Capability")]
    [InlineData("Capability")]
    public void StructuredProperties_RedactCredentialHeadersIncludingNestedValues(string header)
    {
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().ConfigureHonuaRequestDiagnostics().WriteTo.Sink(sink).CreateLogger();
        logger.ForContext(header, "synthetic-marker")
            .ForContext("Details", new Dictionary<string, object> { [header] = new[] { "synthetic-marker" } }, destructureObjects: true)
            .Information("Safe request {CorrelationId}", "safe-correlation");
        var entry = Assert.Single(sink.Events);
        Assert.DoesNotContain("synthetic-marker", string.Join(' ', entry.Properties.Values), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", string.Join(' ', entry.Properties.Values), StringComparison.Ordinal);
        Assert.Contains("safe-correlation", entry.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("KeyHash", "12ab34cd")]
    [InlineData("KeyFamily", "user")]
    [InlineData("KeyFamily", "query")]
    [InlineData("KeyFamily", "admin-auth:session")]
    public void SafeDiagnosticIdentifiers_RetainCorrelation(string name, string value)
    {
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().ConfigureHonuaRequestDiagnostics().WriteTo.Sink(sink).CreateLogger();
        logger.ForContext(name, value).Information("Safe diagnostic event");
        Assert.Equal(value, Assert.IsType<ScalarValue>(Assert.Single(sink.Events).Properties[name]).Value);
    }

    [Theory]
    [InlineData("KeyHash")]
    [InlineData("KeyFamily")]
    public void SafeDiagnosticNames_DoNotExemptRawCredentials(string name)
    {
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().ConfigureHonuaRequestDiagnostics().WriteTo.Sink(sink).CreateLogger();
        logger.ForContext(name, "synthetic-marker").Information("Request {Url}", $"https://example.test/?{name}=synthetic-marker");
        var entry = Assert.Single(sink.Events);
        Assert.DoesNotContain("synthetic-marker", string.Join(' ', entry.Properties.Values), StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("Header Bearer top-secret-bearer-token failed", "top-secret-bearer-token", "Bearer [REDACTED]")]
    [InlineData("Header Basic dXNlcjpzZWNyZXQ= failed", "dXNlcjpzZWNyZXQ=", "Basic [REDACTED]")]
    [InlineData("Header SharedKey acct:AbCdEf12345== failed", "acct:AbCdEf12345==", "SharedKey [REDACTED]")]
    [InlineData("Token eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signatureValue123 expired", "signatureValue123", "[REDACTED]")]
    [InlineData("Host=db.internal;Port=5432;Username=app;Password=SuperSecretPwd!;Database=honua", "SuperSecretPwd!", "Password=[REDACTED]")]
    [InlineData("Host=db.internal;Pwd=ShortSecret;Database=honua", "ShortSecret", "Pwd=[REDACTED]")]
    [InlineData("postgres://honua_user:DbPass123@db.internal:5432/honua", "DbPass123", "postgres://[REDACTED]@db.internal:5432/honua")]
    [InlineData("amqp://:BrokerSecret99@broker.internal:5672", "BrokerSecret99", "amqp://[REDACTED]@broker.internal:5672")]
    [InlineData("GET /api/v1/attachments/downloads/live-attachment-token", "live-attachment-token", "/api/v1/attachments/downloads/[REDACTED]")]
    public void StructuredProperties_ScrubSecretsInStringValues(string input, string secretMarker, string expectedFragment)
    {
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().ConfigureHonuaRequestDiagnostics().WriteTo.Sink(sink).CreateLogger();

        logger.Information("Diagnostic {Detail}", input);

        var entry = Assert.Single(sink.Events);
        var rendered = entry.RenderMessage(CultureInfo.InvariantCulture);
        Assert.DoesNotContain(secretMarker, rendered, StringComparison.Ordinal);
        Assert.Contains(expectedFragment, rendered, StringComparison.Ordinal);
    }

    [UnitTest]
    public void RedactingFormatter_ScrubsExceptionSecretsAndProducesValidCompactJson()
    {
        var exception = new InvalidOperationException(
            "Failed connecting to postgres://admin:PgSecret99@db.local:5432/honua with " +
            "Host=db.local;Password=\"Quoted;Secret\";Database=honua, " +
            "Bearer bearer-leak-token, " +
            "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyIn0.jwtSignatureLeak, " +
            "and /api/v1/attachments/downloads/download-token-leak");
        var logEvent = new LogEvent(
            DateTimeOffset.UnixEpoch,
            LogEventLevel.Error,
            exception,
            MessageTemplate.Empty,
            []);

        var formatter = RequestLogRedaction.CreateRedactingFormatter(new CompactJsonFormatter());
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        formatter.Format(logEvent, writer);

        var jsonText = writer.ToString();
        using var document = JsonDocument.Parse(jsonText);
        var formattedException = document.RootElement.GetProperty("@x").GetString();
        Assert.NotNull(formattedException);
        Assert.Contains("InvalidOperationException", formattedException, StringComparison.Ordinal);
        foreach (var secret in new[] { "PgSecret99", "Quoted;Secret", "bearer-leak-token", "jwtSignatureLeak", "download-token-leak" })
        {
            Assert.DoesNotContain(secret, jsonText, StringComparison.Ordinal);
        }
    }

    private sealed class CaptureSink : ILogEventSink
    {
        private readonly object gate = new();
        private readonly List<LogEvent> events = [];
        private TaskCompletionSource emitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<LogEvent> Events
        {
            get
            {
                lock (gate)
                {
                    return events.ToArray();
                }
            }
        }

        public void Emit(LogEvent logEvent)
        {
            TaskCompletionSource captured;
            lock (gate)
            {
                events.Add(logEvent);
                captured = emitted;
                emitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            captured.SetResult();
        }

        public async Task WaitForEventsAsync(TimeSpan timeout, params string[] messageTemplatePrefixes)
        {
            using var expiry = new CancellationTokenSource(timeout);
            while (true)
            {
                Task nextEmit;
                lock (gate)
                {
                    if (messageTemplatePrefixes.All(prefix =>
                        events.Any(entry => entry.MessageTemplate.Text.StartsWith(prefix, StringComparison.Ordinal))))
                    {
                        return;
                    }

                    nextEmit = emitted.Task;
                }

                try
                {
                    await nextEmit.WaitAsync(expiry.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new CaptureLogger(Messages);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<string> messages) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}
