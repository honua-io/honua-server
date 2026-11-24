// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Db.Postgres.Features.Infrastructure.Resilience;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Progress;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Polly.CircuitBreaker;
using Polly.Wrap;

namespace Honua.Server.Tests.Infrastructure;

// A database that is stopped, failing over or out of pooled connections is a retryable outage,
// and a 5xx is logged as a server fault whatever the exception type is named.
[Collection("GlobalExceptionMiddleware")]
[Protocol(TestProtocols.Admin)]
public sealed class GlobalExceptionMiddlewareOutageTests : IDisposable
{
    private const int UnhandledExceptionEventId = 5005;
    private const int FastPathEventId = 5020;
    private const string GeoServicesQueryPath = "/rest/services/roads/FeatureServer/0/query";

    private static readonly Dictionary<string, Func<Exception>> Throwers = new(StringComparer.Ordinal)
    {
        ["/db-refused"] = () => new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused)),
        ["/db-pool-exhausted"] = () => new NpgsqlException("The connection pool has been exhausted", new TimeoutException()),
        ["/db-admin-shutdown"] = () => Postgres("57P01", "terminating connection due to administrator command"),
        ["/db-too-many-connections"] = () => Postgres("53300", "sorry, too many clients already"),
        ["/db-wrapped-refused"] = () => new InvalidOperationException(
            "Layer read failed",
            new NpgsqlException("Failed to connect", new SocketException((int)SocketError.ConnectionRefused))),
        [GeoServicesQueryPath] = () => Postgres("57P01", "terminating connection due to administrator command"),
        ["/db-deadlock"] = () => Postgres("40P01", "deadlock detected"),
        ["/db-syntax"] = () => Postgres("42601", "syntax error at or near \"FROM\""),
        ["/db-unique"] = () => Postgres("23505", "duplicate key value violates unique constraint"),
        ["/db-wrapped-mixed-aggregate"] = () => new InvalidOperationException(
            "Batch read failed",
            new AggregateException(Postgres("08006", "connection failure"), Postgres("42601", "syntax error"))),
        ["/wrapped-validation"] = () => new ValidationException(
            "The layer is invalid.", Postgres("57P01", "terminating connection due to administrator command")),
        ["/progress-unavailable"] = () => new DistributedProgressStateUnavailableException(),
        ["/circuit-open"] = () => new BrokenCircuitException("Circuit is open"),
        ["/key-not-found"] = () => new KeyNotFoundException("The given key 'layer-7' was not present in the dictionary."),
        ["/options-invalid"] = () => new OptionsValidationException("Limits", typeof(LimitsOptions), ["MaxRecordCount must be positive."]),
        ["/argument-invalid"] = () => new ArgumentException("Invalid argument provided"),
    };

    private readonly ILogger<GlobalExceptionMiddleware> _logger = Substitute.For<ILogger<GlobalExceptionMiddleware>>();
    private readonly IHost _host;
    private readonly HttpClient _client;

    public GlobalExceptionMiddlewareOutageTests()
    {
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        _host = new HostBuilder()
            .ConfigureWebHost(webHost => webHost
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddLogging();
                    services.Configure<LimitsOptions>(_ => { });
                    services.AddSingleton<ILogger<GlobalExceptionMiddleware>>(_logger);
                })
                .Configure(app =>
                {
                    app.UseGlobalExceptionHandling();
                    app.Run(context => throw Throwers[context.Request.Path.Value!]());
                }))
            .Build();
        _host.Start();
        _client = _host.GetTestServer().CreateClient();
    }

    [UnitTheory]
    [Operation(Operations.ErrorHandling)]
    [InlineData("/db-refused")]
    [InlineData("/db-pool-exhausted")]
    [InlineData("/db-admin-shutdown")]
    [InlineData("/db-too-many-connections")]
    [InlineData("/db-wrapped-refused")]
    public async Task DatabaseUnavailable_Returns503WithRetryableMetadata(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (response.Headers.RetryAfter?.Delta).Should().Be(TimeSpan.FromSeconds(5));
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        var problem = await ReadProblemAsync(response);
        problem.GetProperty("status").GetInt32().Should().Be(503);
        problem.GetProperty("detail").GetString().Should().Contain("The database is temporarily unavailable.");
        problem.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problem.GetProperty("code").GetString().Should().Be("service_unavailable");
    }

    [UnitTheory]
    [Operation(Operations.ErrorHandling)]
    [InlineData("/db-deadlock")]
    [InlineData("/db-syntax")]
    [InlineData("/db-unique")]
    [InlineData("/db-wrapped-mixed-aggregate")]
    public async Task PermanentDatabaseError_StaysA500WithoutRetryHint(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Headers.Contains("Honua-Retryable").Should().BeFalse();
        response.Headers.Contains("Retry-After").Should().BeFalse();
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("An unexpected error occurred");
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task RealRefusedConnection_FromNpgsql_MapsToRetryable503()
    {
        var port = UnusedLoopbackPort();
        await using var connection = new NpgsqlConnection($"Host=127.0.0.1;Port={port};Timeout=2;Pooling=false");

        var failure = await Record.ExceptionAsync(() => connection.OpenAsync());

        failure.Should().BeAssignableTo<NpgsqlException>();
        ExceptionMapper.Map(failure!).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task GeoServicesDatabaseOutage_ReturnsHttp503InArcGisEnvelope()
    {
        var response = await _client.GetAsync(GeoServicesQueryPath);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (response.Headers.RetryAfter?.Delta).Should().Be(TimeSpan.FromSeconds(5));
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        var body = await ReadProblemAsync(response);
        body.GetProperty("error").GetProperty("code").GetInt32().Should().Be(503);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task OpenPostgresConnectionCircuit_ReturnsGeoServices503WithRetryDelay()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=localhost");
        var policy = (AsyncPolicyWrap)ResiliencePolicies.GetConnectionRetryPolicy(dataSource);
        var circuit = (AsyncCircuitBreakerPolicy)policy.Inner;
        var settings = ResiliencePolicyOptions.Default;
        for (var attempt = 0; attempt < settings.CircuitBreakerFailures; attempt++)
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                circuit.ExecuteAsync(() => Task.FromException(new TimeoutException("Connection timed out."))));
        }

        var failure = await Assert.ThrowsAsync<ServiceUnavailableException>(() => dataSource.OpenConnectionWithRetryAsync());

        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = _host.Services };
        context.Request.Path = GeoServicesQueryPath;
        context.Response.Body = body;
        await StandardErrorHelpers.CreateFromException(context, failure).ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("30");
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        body.Position = 0;
        using var json = await JsonDocument.ParseAsync(body);
        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(503);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task ValidationWithDatabaseCause_KeepsItsBadRequestMapping()
    {
        var response = await _client.GetAsync("/wrapped-validation");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Contains("Retry-After").Should().BeFalse();
        var problem = await ReadProblemAsync(response);
        problem.GetProperty("detail").GetString().Should().Contain("The layer is invalid.");
    }

    [UnitTheory]
    [Operation(Operations.ErrorHandling)]
    [InlineData("/circuit-open")]
    [InlineData("/progress-unavailable")]
    public async Task ServiceUnavailable_503CarriesRetryableMetadataWithoutRetryDelay(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.GetValues("Honua-Retryable").Should().ContainSingle().Which.Should().Be("true");
        response.Headers.Contains("Retry-After").Should().BeFalse();
        var problem = await ReadProblemAsync(response);
        problem.GetProperty("retryable").GetBoolean().Should().BeTrue();
        problem.GetProperty("code").GetString().Should().Be("service_unavailable");
    }

    [UnitTheory]
    [Operation(Operations.ErrorHandling)]
    [InlineData("/key-not-found")]
    [InlineData("/options-invalid")]
    public async Task ServerFaultWithFastPathName_IsLoggedAsUnhandledError(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        LoggedEntries().Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error && entry.EventId == UnhandledExceptionEventId);
        LoggedEntries().Should().NotContain(entry => entry.EventId == FastPathEventId);
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task ClientFault_StaysOnTheInformationFastPath()
    {
        var response = await _client.GetAsync("/argument-invalid");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        LoggedEntries().Should().ContainSingle(entry =>
            entry.Level == LogLevel.Information && entry.EventId == FastPathEventId);
        LoggedEntries().Should().NotContain(entry => entry.EventId == UnhandledExceptionEventId);
    }

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    private static PostgresException Postgres(string sqlState, string message)
        => new(messageText: message, severity: "FATAL", invariantSeverity: "FATAL", sqlState: sqlState);

    private static int UnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<JsonElement> ReadProblemAsync(HttpResponseMessage response)
        => JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());

    private IEnumerable<(LogLevel Level, int EventId)> LoggedEntries()
        => _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => ((LogLevel)call.GetArguments()[0]!, ((EventId)call.GetArguments()[1]!).Id));
}
