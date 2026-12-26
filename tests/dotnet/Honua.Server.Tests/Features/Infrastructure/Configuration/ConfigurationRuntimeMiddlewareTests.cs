// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Infrastructure.RateLimiting;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Configuration;

[Collection("UnitTest")]
[Protocol(TestProtocols.Infrastructure)]
public sealed class ConfigurationRuntimeMiddlewareTests
{
    [UnitTest]
    public async Task UseSharedConfiguration_MalformedDataSource_DefersConstructionUntilGuardedPreflight()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<NpgsqlDataSource>(_ => throw new ArgumentException("Malformed connection string."));
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        var configure = () => app.UseSharedConfiguration();

        configure.Should().NotThrow();
    }

    [UnitTest]
    public async Task UseRateLimiting_DatabaseBackedPolicy_DefersConstructionUntilRequests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IRateLimitPolicyStore>(_ => throw new ArgumentException("Malformed connection string."));
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        app.UseRateLimiting();
        var build = () => app.Build();

        build.Should().NotThrow();
    }

    [UnitTheory]
    [InlineData("/healthz/live", StatusCodes.Status204NoContent, 0)]
    [InlineData("/healthz/live/", StatusCodes.Status204NoContent, 0)]
    [InlineData("/healthz/deep", StatusCodes.Status204NoContent, 0)]
    [InlineData("/healthz/deep/", StatusCodes.Status204NoContent, 0)]
    [InlineData("/HEALTHZ/DEEP/", StatusCodes.Status204NoContent, 0)]
    [InlineData("/healthz/deep/metadata", StatusCodes.Status503ServiceUnavailable, 1)]
    [InlineData("/api/v1/admin/metadata", StatusCodes.Status503ServiceUnavailable, 1)]
    public async Task UseSharedConfiguration_UnmigratedDatabase_DefersResolutionAndRefusesProtectedRequests(
        string path, int expectedStatus, int expectedResolutions)
    {
        var resolutions = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_ => NpgsqlDataSource.Create("Host=localhost;Database=unmigrated;Username=test;Password=test"));
        services.AddSingleton<ConfigurationRuntimeRefresh>(_ =>
        {
            resolutions++;
            throw new InvalidOperationException("Schema has not been migrated yet.");
        });
        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);

        app.UseSharedConfiguration();
        resolutions.Should().Be(0);
        app.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = path;

        await app.Build()(context);

        context.Response.StatusCode.Should().Be(expectedStatus);
        resolutions.Should().Be(expectedResolutions);
    }

    [UnitTest]
    public async Task HandleRefreshFailureAsync_TransientDatabaseOutage_ReturnsStableCodeRetryAfterAndLogsTransitionsOnce()
    {
        var logger = new RecordingLogger();
        var outage = new ConfigurationRuntimeMiddleware.DatabaseOutageState();
        var transient = new NpgsqlException("connection refused", new System.Net.Sockets.SocketException());

        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var first = CreateJsonContext("/api/v1/admin/metadata", provider);
        await ConfigurationRuntimeMiddleware.HandleRefreshFailureAsync(first, logger, (transient, outage));
        var second = CreateJsonContext("/api/v1/admin/metadata", provider);
        await ConfigurationRuntimeMiddleware.HandleRefreshFailureAsync(second, logger, (transient, outage));
        ConfigurationRuntimeMiddleware.RecordDatabaseRecovered(logger, outage);
        ConfigurationRuntimeMiddleware.RecordDatabaseRecovered(logger, outage);

        first.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        first.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrWhiteSpace();
        first.Response.Headers["honua-error-code"].ToString().Should().Be(
            Honua.Core.Features.Infrastructure.Backpressure.BackpressureMetadata.ConfigurationDatabaseUnavailableCode);
        ReadBody(first).Should().Contain("cannot read its configuration from the database");
        logger.Messages.Count(m => m.Contains("outage started", StringComparison.Ordinal)).Should().Be(1);
        logger.Messages.Count(m => m.Contains("outage ended", StringComparison.Ordinal)).Should().Be(1);
    }

    private static DefaultHttpContext CreateJsonContext(string path, IServiceProvider requestServices)
    {
        var context = new DefaultHttpContext { RequestServices = requestServices };
        context.Request.Path = path;
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadBody(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return reader.ReadToEnd();
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
