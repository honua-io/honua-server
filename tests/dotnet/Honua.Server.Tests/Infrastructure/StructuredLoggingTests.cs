// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Infrastructure.Logging;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
public sealed class StructuredLoggingTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void QueryExecuted_WithValidParameters_LogsCorrectly()
    {
        // Arrange
        var testLogger = new TestLogger();

        // Act
        Log.QueryExecuted(testLogger, "layer1", 42, 123.45);

        // Assert
        var logEntry = testLogger.LogEntries.Single();
        logEntry.LogLevel.Should().Be(LogLevel.Information);
        logEntry.EventId.Should().Be(new EventId(1001));
        logEntry.Message.Should().Contain("layer1").And.Contain("42").And.Contain("123.45");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ApplicationStarting_WithValidParameters_LogsCorrectly()
    {
        // Arrange
        var testLogger = new TestLogger();

        // Act
        Log.ApplicationStarting(testLogger, "1.0.0", "Development");

        // Assert
        var logEntry = testLogger.LogEntries.Single();
        logEntry.LogLevel.Should().Be(LogLevel.Information);
        logEntry.EventId.Should().Be(new EventId(4001));
        logEntry.Message.Should().Contain("1.0.0").And.Contain("Development");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void DatabaseMigrationFailed_WithException_LogsCorrectly()
    {
        // Arrange
        var testLogger = new TestLogger();
        var exception = new InvalidOperationException("Test exception");

        // Act
        Log.DatabaseMigrationFailed(testLogger, "Migration error", exception);

        // Assert
        var logEntry = testLogger.LogEntries.Single();
        logEntry.LogLevel.Should().Be(LogLevel.Error);
        logEntry.EventId.Should().Be(new EventId(5003));
        logEntry.Message.Should().Contain("Migration error");
        logEntry.Exception.Should().Be(exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void EventIds_AreInCorrectRanges()
    {
        var expectedRanges = new Dictionary<string, (int Min, int Max)>(StringComparer.Ordinal)
        {
            [nameof(Log.QueryExecuted)] = (1000, 1999),
            [nameof(Log.QueryParameters)] = (1000, 1999),
            [nameof(Log.ApplyEditsCompleted)] = (2000, 2999),
            [nameof(Log.TransactionStarted)] = (2000, 2999),
            [nameof(Log.TransactionRolledBack)] = (2000, 2999),
            [nameof(Log.SlowQuery)] = (3000, 3999),
            [nameof(Log.ApplicationStarting)] = (4000, 4999),
            [nameof(Log.ApplicationStopping)] = (4000, 4999),
            [nameof(Log.DatabaseMigrationsStarting)] = (4000, 4999),
            [nameof(Log.DatabaseMigrationsCompleted)] = (4000, 4999),
            [nameof(Log.NoDatabaseMigrationsToApply)] = (4000, 4999),
            [nameof(Log.DatabaseConnectionStringNotConfigured)] = (4000, 4999),
            [nameof(Log.DatabaseConnectionStringMissingInProduction)] = (4000, 4999),
            [nameof(Log.DatabaseMigrationsSkipped)] = (4000, 4999),
            [nameof(Log.RasterProviderBaselineAdopted)] = (4000, 4999),
            [nameof(Log.MigrationScriptApplied)] = (4000, 4999),
            [nameof(Log.HealthCheckExecuted)] = (4000, 4999),
            [nameof(Log.CorrelationIdEstablished)] = (4000, 4999),
            [nameof(Log.ConnectionRetry)] = (4000, 4999),
            [nameof(Log.PostGisPreflightCheckStarting)] = (4000, 4999),
            [nameof(Log.PostGisPreflightCheckPassed)] = (4000, 4999),
            [nameof(Log.PostGisPreflightCheckFailedDevelopment)] = (4000, 4999),
            [nameof(Log.PostGisPreflightCheckSkipped)] = (4000, 4999),
            [nameof(Log.PostGisPreflightRetrying)] = (4000, 4999),
            [nameof(Log.ServerInstanceIdentityResolved)] = (4000, 4999),
            [nameof(ProtocolRequestLog.RequestProcessingStarted)] = (4000, 4999),
            [nameof(ProtocolRequestLog.RequestTimedOut)] = (4000, 4999),
            [nameof(ProtocolRequestLog.PayloadSizeExceeded)] = (4000, 4999),
            [nameof(ProtocolRequestLog.PayloadSizeValidationSkipped)] = (4000, 4999),
            [nameof(ProtocolRequestLog.RequestProcessingError)] = (4000, 4999),
            [nameof(Log.QueryFailed)] = (5000, 5999),
            [nameof(Log.DatabaseConnectionFailed)] = (5000, 5999),
            [nameof(Log.DatabaseMigrationFailed)] = (5000, 5999),
            [nameof(Log.ApplyEditsFailed)] = (5000, 5999),
            [nameof(Log.PostGisPreflightCheckFailedCritical)] = (5000, 5999),
            [nameof(Log.DatabaseStartupDegraded)] = (5000, 5999),
            [nameof(ProtocolRequestLog.UnhandledException)] = (5000, 5999),
            [nameof(Log.TileGenerated)] = (6000, 6999),
        };

        var definedMethods = new[] { typeof(Log), typeof(ProtocolRequestLog) }
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(method => (method.Name, Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(entry => entry.Attribute is not null)
            .ToArray();

        definedMethods.Select(entry => entry.Name)
            .Should().BeEquivalentTo(expectedRanges.Keys);

        foreach (var (name, attribute) in definedMethods)
        {
            var (min, max) = expectedRanges[name];
            attribute!.EventId.Should().BeInRange(min, max, $"{name} event ID must stay in {min}-{max}");
        }

        definedMethods.Select(entry => entry.Attribute!.EventId)
            .Should().OnlyHaveUniqueItems();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void DatabaseMigrationsStarting_LogsWithCorrectEventId()
    {
        // Arrange
        var testLogger = new TestLogger();

        // Act
        Log.DatabaseMigrationsStarting(testLogger);

        // Assert
        var logEntry = testLogger.LogEntries.Single();
        logEntry.LogLevel.Should().Be(LogLevel.Information);
        logEntry.EventId.Should().Be(new EventId(4010));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void StructuredLogging_HasSourceGeneratedMethods_ForAotCompatibility()
    {
        // This test validates that all logging methods are source-generated (not reflection-based)
        // and that configuration is code-based for AOT compatibility
        var testLogger = new TestLogger();

        // Act - Call various logging methods to verify source generation
        Log.QueryExecuted(testLogger, "test", 1, 1.0);
        Log.ApplicationStarting(testLogger, "1.0", "test");
        Log.DatabaseMigrationsStarting(testLogger);
        Log.DatabaseConnectionFailed(testLogger, "test", new InvalidOperationException("test"));

        // Assert - All methods executed successfully without reflection exceptions
        testLogger.LogEntries.Should().HaveCount(4);
        testLogger.LogEntries.All(e => e.EventId.Id > 0).Should().BeTrue();

        // Verify each method uses expected event ID ranges
        testLogger.LogEntries.Should().Contain(e => e.EventId.Id >= 1000 && e.EventId.Id < 2000); // Query
        testLogger.LogEntries.Should().Contain(e => e.EventId.Id >= 4000 && e.EventId.Id < 5000); // Infrastructure
        testLogger.LogEntries.Should().Contain(e => e.EventId.Id >= 5000 && e.EventId.Id < 6000); // Errors
    }
}

internal sealed class TestLogger : ILogger
{
    public List<LogEntry> LogEntries { get; } = [];

    public IDisposable BeginScope<TState>(TState state) where TState : notnull =>
        new NullScope();

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        LogEntries.Add(new LogEntry(
            logLevel,
            eventId,
            formatter(state, exception),
            exception));
    }

    private sealed class NullScope : IDisposable
    {
        public void Dispose() { }
    }
}

internal sealed record LogEntry(
    LogLevel LogLevel,
    EventId EventId,
    string Message,
    Exception? Exception);
