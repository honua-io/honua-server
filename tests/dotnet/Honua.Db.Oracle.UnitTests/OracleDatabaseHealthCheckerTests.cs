// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Oracle;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.Db.Oracle.Features.HealthCheck;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace Honua.Db.Oracle.UnitTests;

[Trait("Tier", "Fast")]
public sealed class OracleDatabaseHealthCheckerTests
{
    [Fact]
    public void AddOracleFeatureProvider_StandaloneRegistration_ResolvesOracleDatabaseHealthChecker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOracleFeatureProvider(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var checker = scope.ServiceProvider.GetRequiredService<IDatabaseHealthChecker>();
        Assert.IsType<OracleDatabaseHealthChecker>(checker);
    }

    [Fact]
    public void AddOracleFeatureProvider_WithPrimaryHealthCheckerAlreadyRegistered_PreservesPrimaryChecker()
    {
        var primary = new StubPrimaryHealthChecker();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IDatabaseHealthChecker>(_ => primary);
        services.AddOracleFeatureProvider(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        Assert.Same(primary, scope.ServiceProvider.GetRequiredService<IDatabaseHealthChecker>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<OracleDatabaseHealthChecker>());
    }

    [Fact]
    public async Task IsDatabaseHealthyAsync_WhenConnectionOpenFails_ReturnsFalseAndLogsWarning()
    {
        var logger = new RecordingLogger<OracleDatabaseHealthChecker>();
        var checker = new OracleDatabaseHealthChecker(
            new ThrowingOracleConnectionFactory(new InvalidOperationException("connection unavailable")),
            logger);

        var healthy = await checker.IsDatabaseHealthyAsync(CancellationToken.None);

        Assert.False(healthy);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(7105, entry.EventId.Id);
    }

    [Fact]
    public async Task IsDatabaseHealthyAsync_WhenCallerCancels_RethrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var checker = new OracleDatabaseHealthChecker(
            new ThrowingOracleConnectionFactory(new OperationCanceledException(cts.Token)),
            NullLogger<OracleDatabaseHealthChecker>.Instance);

        await Assert.ThrowsAsync<OperationCanceledException>(() => checker.IsDatabaseHealthyAsync(cts.Token));
    }

    [Fact]
    public async Task IsDatabaseHealthyAsync_WhenInternalTimeoutOccursWithoutCallerCancellation_ReturnsFalse()
    {
        var logger = new RecordingLogger<OracleDatabaseHealthChecker>();
        var checker = new OracleDatabaseHealthChecker(
            new ThrowingOracleConnectionFactory(new TimeoutException("driver timeout")),
            logger);

        var healthy = await checker.IsDatabaseHealthyAsync(CancellationToken.None);

        Assert.False(healthy);
        Assert.Single(logger.Entries);
    }

    private sealed class StubPrimaryHealthChecker : IDatabaseHealthChecker
    {
        public Task<bool> IsDatabaseHealthyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class ThrowingOracleConnectionFactory(Exception exception) : IOracleConnectionFactory
    {
        public Task<OracleConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
            => Task.FromException<OracleConnection>(exception);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, EventId EventId, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId, exception));
    }
}
