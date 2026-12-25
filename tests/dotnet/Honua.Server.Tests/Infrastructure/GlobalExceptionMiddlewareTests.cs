// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Progress;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Polly.CircuitBreaker;
using ValidationException = Honua.Core.Exceptions.ValidationException;

namespace Honua.Server.Tests.Infrastructure;

[Collection("GlobalExceptionMiddleware")]
public class GlobalExceptionMiddlewareTests : IDisposable
{
    private readonly TestServer _server;
    private readonly HttpClient _client;
    private readonly TestLogger<GlobalExceptionMiddleware> _logger = new();

    public GlobalExceptionMiddlewareTests()
    {
        // The OData-formatted error path (OData-Version header + ODataError JSON
        // envelope) is dispatched through StandardErrorResponseFormatter's
        // ODataErrorFormatterOverride delegate, which production installs in
        // ODataServiceCollectionExtensions.AddOData(). This minimal test host
        // does not call AddOData(), so install just the error-formatter override
        // it relies on (idempotent — production assigns the same delegate).
        StandardErrorResponseFormatter.ODataErrorFormatterOverride = ODataErrorFormatter.Format;

        var builder = new HostBuilder()
            .ConfigureWebHost(webHost =>
            {
                webHost.UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddLogging();
                        services.Configure<LimitsOptions>(_ => { });
                        services.AddSingleton<ILogger<GlobalExceptionMiddleware>>(_logger);
                    })
                    .Configure(app =>
                    {
                        app.UseCorrelationId(); // Need this for correlation ID in exceptions
                        app.UseGlobalExceptionHandling();
                        app.Run(async context =>
                        {
                            var path = context.Request.Path.Value;
                            if (path is not null)
                            {
                                if (path.Contains("throw-started"))
                                {
                                    await context.Response.StartAsync();
                                    await context.Response.WriteAsync("partial");
                                    ThrowResponseStartedException();
                                }

                                ThrowForTestPath(path);
                            }

                            await context.Response.WriteAsync("OK");
                        });
                    });
            });

        var host = builder.Build();
        host.Start();

        _server = host.GetTestServer();
        _client = _server.CreateClient();
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ArgumentException_Returns400BadRequest()
    {
        // Act
        var response = await _client.GetAsync("/throw-argument");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Bad Request");
        problemDetails.GetProperty("detail").GetString().Should().Be("Invalid request parameters.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(400);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_UnauthorizedAccessException_Returns401Unauthorized()
    {
        // Act
        var response = await _client.GetAsync("/throw-unauthorized");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Unauthorized");
        problemDetails.GetProperty("detail").GetString().Should().Be("Authentication is required to access this resource.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(401);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_IdentityModelInvalidOperation_Returns401Unauthorized()
    {
        // Act
        var response = await _client.GetAsync("/throw-auth-invalid");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Unauthorized");
        problemDetails.GetProperty("detail").GetString().Should().Be("Authentication is required to access this resource.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(401);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_TimeoutException_Returns408RequestTimeout()
    {
        // Act
        var response = await _client.GetAsync("/throw-timeout");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Request Timeout");
        problemDetails.GetProperty("detail").GetString().Should().Be("The request timed out.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(408);

        _logger.LogEntries.Should().ContainSingle(entry =>
            entry.EventId.Id == 4051 &&
            entry.LogLevel == LogLevel.Warning &&
            entry.Message.Contains("/throw-timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_OperationCanceledException_Returns408RequestTimeout()
    {
        // Act
        var response = await _client.GetAsync("/throw-cancelled");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Request Timeout");
        problemDetails.GetProperty("detail").GetString().Should().Be("The request was cancelled or timed out.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(408);

        _logger.LogEntries.Should().Contain(entry =>
            entry.EventId.Id == 4051 &&
            entry.LogLevel == LogLevel.Warning &&
            entry.Message.Contains("/throw-cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_UnhandledException_Returns500InternalServerError()
    {
        // Act
        var response = await _client.GetAsync("/throw-unhandled");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Internal Server Error");
        problemDetails.GetProperty("detail").GetString().Should().Be("An unexpected error occurred while processing the request.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(500);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ResourceNotFoundException_Returns404NotFound()
    {
        // Act
        var response = await _client.GetAsync("/throw-notfound");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Not Found");
        problemDetails.GetProperty("detail").GetString().Should().Be("The requested resource was not found.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(404);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ResourceConflictException_Returns409Conflict()
    {
        // Act
        var response = await _client.GetAsync("/throw-conflict");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Conflict");
        problemDetails.GetProperty("detail").GetString().Should().Be("The request could not be completed due to a conflict with the current state.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(409);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_OgcPath_ResourceConflictException_ReturnsProblemDetails()
    {
        // Act
        var response = await _client.GetAsync("/ogc/features/throw-conflict");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Conflict");
        problemDetails.GetProperty("status").GetInt32().Should().Be(409);
    }
    [Fact]
    public async Task GlobalExceptionMiddleware_SuccessfulRequest_PassesThrough()
    {
        // Act
        var response = await _client.GetAsync("/success");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Be("OK");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ODataPath_ReturnsODataErrorFormat()
    {
        // Arrange
        _client.DefaultRequestHeaders.Add("Accept", "application/json");

        // Act
        var response = await _client.GetAsync("/odata/throw-general");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Headers.Should().ContainKey("OData-Version");
        response.Headers.GetValues("OData-Version").First().Should().Be("4.01");

        var content = await response.Content.ReadAsStringAsync();
        // OData error format should have "error" property with nested structure
        content.Should().Contain("\"error\":");
        content.Should().Contain("\"code\":");
        content.Should().Contain("\"message\":");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ODataPath_ServiceUnavailable_ReturnsODataErrorFormat()
    {
        // Act
        var response = await _client.GetAsync("/odata/throw-unavailable");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.Should().ContainKey("OData-Version");

        var content = await response.Content.ReadAsStringAsync();
        var error = JsonSerializer.Deserialize<ODataError>(content);

        error.Should().NotBeNull();
        error!.Error.Code.Should().Be("ServiceUnavailable");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_GeoServicesPath_ReturnsGeoServicesErrorFormat()
    {
        // Act
        var response = await _client.GetAsync("/rest/services/throw-general");

        // Assert
        await response.AssertGeoServicesErrorAsync(500);

        var content = await response.Content.ReadAsStringAsync();
        var error = JsonSerializer.Deserialize<ApiErrorResponse>(content);

        error.Should().NotBeNull();
        error!.Error.Code.Should().Be(500);
        error.Error.Message.Should().Be("Internal Server Error");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_OgcFeaturesPath_ReturnsProblemDetailsFormat()
    {
        // Act
        var response = await _client.GetAsync("/ogc/features/throw-general");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Internal Server Error");
        problemDetails.GetProperty("detail").GetString().Should().Be("An unexpected error occurred while processing the request.");
        problemDetails.GetProperty("status").GetInt32().Should().Be(500);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ValidationException_Returns400BadRequest()
    {
        // Act
        var response = await _client.GetAsync("/throw-validation");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Bad Request");
        // ValidationException messages are designed to be safe and should be exposed
        var detail = problemDetails.GetProperty("detail").GetString();
        detail.Should().Contain("Field 'name' is required.");
        detail.Should().Contain("Missing required field: name");
        problemDetails.GetProperty("status").GetInt32().Should().Be(400);
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ServiceUnavailableException_Returns503ServiceUnavailable()
    {
        // Act
        var response = await _client.GetAsync("/throw-unavailable");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Service Unavailable");
        var detail = problemDetails.GetProperty("detail").GetString();
        detail.Should().Contain("The service is temporarily unavailable. Please try again later.");
        detail.Should().Contain("Retry-After: 30s");
        problemDetails.GetProperty("status").GetInt32().Should().Be(503);

        // Should include Retry-After header
        response.Headers.Should().ContainKey("Retry-After");
        response.Headers.GetValues("Retry-After").First().Should().Be("30");
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        problemDetails.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problemDetails.GetProperty("code").GetString().Should().Be("service_unavailable");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_BrokenCircuitException_Returns503ServiceUnavailable()
    {
        // Act
        var response = await _client.GetAsync("/throw-circuit");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.Contains("Retry-After").Should().BeFalse();

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Service Unavailable");
        problemDetails.GetProperty("status").GetInt32().Should().Be(503);
        problemDetails.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problemDetails.GetProperty("code").GetString().Should().Be("service_unavailable");
    }

    [UnitTest]
    public async Task GlobalExceptionMiddleware_DistributedProgressStateUnavailableException_ReturnsRetryable503()
    {
        // Act
        var response = await _client.GetAsync("/throw-progress-unavailable");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.Contains("Retry-After").Should().BeFalse();

        var content = await response.Content.ReadAsStringAsync();
        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);

        problemDetails.GetProperty("title").GetString().Should().Be("Service Unavailable");
        problemDetails.GetProperty("status").GetInt32().Should().Be(503);
        problemDetails.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problemDetails.GetProperty("code").GetString().Should().Be("service_unavailable");
    }

    [UnitTheory]
    [InlineData("/throw-npgsql-refused", 5021)]
    [InlineData("/throw-npgsql-pool-exhausted", 5032)]
    [InlineData("/throw-npgsql-no-answer", 5033)]
    [InlineData("/throw-postgres-53300", 5021)]
    [InlineData("/throw-postgres-57p01", 5021)]
    public async Task GlobalExceptionMiddleware_DatabaseConnectivityFailure_ReturnsRetryable503AndLogsWarning(string path, int eventId)
    {
        _logger.LogEntries.Clear();

        // Act
        var response = await _client.GetAsync(path);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.GetValues("Retry-After").Should().ContainSingle().Which.Should().Be("5");

        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotContain("db.internal");
        content.Should().NotContain("secret");
        content.Should().NotContain("127.0.0.1:5432");

        var problemDetails = JsonSerializer.Deserialize<JsonElement>(content);
        problemDetails.GetProperty("status").GetInt32().Should().Be(503);
        problemDetails.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problemDetails.GetProperty("code").GetString().Should().Be("service_unavailable");
        problemDetails.GetProperty("retryAfterSeconds").GetInt32().Should().Be(5);

        _logger.LogEntries.Should().ContainSingle(entry => entry.EventId.Id == eventId && entry.LogLevel == LogLevel.Warning);
        _logger.LogEntries.Should().NotContain(entry => entry.EventId.Id == 5005);
    }

    [UnitTest]
    public async Task GlobalExceptionMiddleware_GeoServicesPath_DatabaseUnavailable_ReturnsGeoServicesRetryable503()
    {
        // Act
        var response = await _client.GetAsync("/rest/services/throw-npgsql-refused");

        // Assert
        await response.AssertGeoServicesErrorAsync(503);
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.GetValues("Retry-After").Should().ContainSingle().Which.Should().Be("5");

        var content = await response.Content.ReadAsStringAsync();
        var error = JsonSerializer.Deserialize<ApiErrorResponse>(content);
        error.Should().NotBeNull();
        error!.Error.Code.Should().Be(503);
        error.Error.Retryable.Should().BeTrue();
        error.Error.RetryAfterSeconds.Should().Be(5);
    }

    [UnitTest]
    public async Task GlobalExceptionMiddleware_PermanentPostgresException_Remains500WithoutRetryableHeader()
    {
        // Act
        var response = await _client.GetAsync("/throw-postgres-42601");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Headers.Contains("Honua-Retryable").Should().BeFalse();
        response.Headers.Contains("Retry-After").Should().BeFalse();
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_AddsCorrelationIdHeader()
    {
        // Act
        var response = await _client.GetAsync("/throw-general");

        // Assert
        // The X-Correlation-ID header should be added by the middleware
        response.Headers.Should().ContainKey("X-Correlation-ID");
        var correlationId = response.Headers.GetValues("X-Correlation-ID").First();
        correlationId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_InternalServerError_DoesNotLeakExceptionMessage()
    {
        // Act
        var response = await _client.GetAsync("/throw-unhandled");

        // Assert
        var content = await response.Content.ReadAsStringAsync();

        // The raw exception message "This is not implemented" should NOT appear in the response
        content.Should().NotContain("This is not implemented");
        // Should contain a safe generic message instead
        content.Should().Contain("An unexpected error occurred");
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_ResponseStartedException_IsNotSilentlySwallowed()
    {
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAsync("/throw-started"));
        exception.InnerException.Should().NotBeNull();
        exception.InnerException!.ToString().Should().Contain("The response has already started");
        exception.InnerException!.StackTrace.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTheory]
    [InlineData("/throw-key-notfound")]
    [InlineData("/throw-options-validation")]
    [InlineData("/throw-file-notfound")]
    public async Task GlobalExceptionMiddleware_UnmappedNotFoundOrValidation500_LogsUnhandledError(string path)
    {
        _logger.LogEntries.Clear();

        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _logger.LogEntries.Should().ContainSingle(entry =>
            entry.EventId.Id == 5005 &&
            entry.LogLevel == LogLevel.Error);
        _logger.LogEntries.Should().NotContain(entry => entry.EventId.Id == 5020);
    }

    [UnitTheory]
    [InlineData("/throw-notfound", HttpStatusCode.NotFound)]
    [InlineData("/throw-validation", HttpStatusCode.BadRequest)]
    public async Task GlobalExceptionMiddleware_MappedFastPath4xx_LogsAtInformation(
        string path,
        HttpStatusCode expectedStatus)
    {
        _logger.LogEntries.Clear();

        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(expectedStatus);
        _logger.LogEntries.Should().ContainSingle(entry =>
            entry.EventId.Id == 5020 &&
            entry.LogLevel == LogLevel.Information);
        _logger.LogEntries.Should().NotContain(entry => entry.EventId.Id == 5005);
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void ThrowResponseStartedException()
        => throw new InvalidOperationException("The response has already started, the error handler will not be executed.");

    private static void ThrowForTestPath(string path)
    {
        var exception = CreateExceptionForPath(path);
        if (exception is not null)
        {
            throw exception;
        }
    }

    private static Exception? CreateExceptionForPath(string path) => path switch
    {
        _ when path.Contains("throw-argument") => new ArgumentException("Invalid argument provided"),
        _ when path.Contains("throw-unauthorized") => new UnauthorizedAccessException("Access denied"),
        _ when path.Contains("throw-timeout") => new TimeoutException("Operation timed out"),
        _ when path.Contains("throw-cancelled") => new OperationCanceledException("Operation timed out"),
        _ when path.Contains("throw-circuit") => new BrokenCircuitException("Circuit is open"),
        _ when path.Contains("throw-progress-unavailable") => new DistributedProgressStateUnavailableException("Shared progress store unreachable"),
        _ when path.Contains("throw-npgsql-refused") => new NpgsqlException("Failed to connect to 127.0.0.1:5432", new SocketException((int)SocketError.ConnectionRefused)),
        _ when path.Contains("throw-npgsql-pool-exhausted") => new NpgsqlException("The connection pool has been exhausted.", new TimeoutException("Pool timeout")),
        _ when path.Contains("throw-npgsql-no-answer") => new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")),
        _ when path.Contains("throw-postgres-53300") => BuildPostgresException("53300", "Host=db.internal;Password=secret; too_many_connections"),
        _ when path.Contains("throw-postgres-57p01") => BuildPostgresException("57P01", "terminating connection due to administrator command"),
        _ when path.Contains("throw-postgres-42601") => BuildPostgresException("42601", "syntax error at or near SELECT"),
        _ when path.Contains("throw-key-notfound") => new KeyNotFoundException("x"),
        _ when path.Contains("throw-options-validation") => new OptionsValidationException("Export", typeof(LimitsOptions), ["Invalid option"]),
        _ when path.Contains("throw-file-notfound") => new FileNotFoundException("Missing file"),
        _ when path.Contains("throw-notfound") => new ResourceNotFoundException("Resource missing"),
        _ when path.Contains("throw-conflict") => new ResourceConflictException("Resource conflict"),
        _ when path.Contains("throw-validation") => new ValidationException("Field 'name' is required.", ["Missing required field: name"]),
        _ when path.Contains("throw-unavailable") => new ServiceUnavailableException("Database connection failed", 30),
        _ when path.Contains("throw-auth-invalid") => new InvalidOperationException("IDX20803: Unable to obtain configuration from issuer metadata endpoint."),
        _ when path.Contains("throw-general") => new InvalidOperationException("Something went wrong"),
        _ when path.Contains("throw-unhandled") => new NotImplementedException("This is not implemented"),
        _ => null
    };

    private static PostgresException BuildPostgresException(string sqlState, string message)
        => new(messageText: message, severity: "ERROR", invariantSeverity: "ERROR", sqlState: sqlState);

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<LogEntry> LogEntries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            LogEntries.Add(new LogEntry(logLevel, eventId, formatter(state, exception), exception));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed record LogEntry(
        LogLevel LogLevel,
        EventId EventId,
        string Message,
        Exception? Exception);
}
