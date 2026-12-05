// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.Health)]
public sealed class DatabasePreflightTransientClassificationTests
{
    private const string SlotsExhaustedClass = "SQLSTATE 53300 (class 53: insufficient resources)";

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData("53300")] // too_many_connections: remaining connection slots are reserved
    [InlineData("53400")] // configuration_limit_exceeded
    [InlineData("53000")] // insufficient_resources
    [InlineData("57P03")] // cannot_connect_now
    [InlineData("08006")] // connection_failure
    public void IsTransient_WithAvailabilitySqlState_ReturnsTrue(string sqlState)
    {
        PostgresPreflightFailureClassifier.IsTransient(BuildPostgresException(sqlState)).Should().BeTrue();
    }

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData("0A000")] // feature_not_supported: PostGIS library/extension version mismatch
    [InlineData("42704")] // undefined_object: type geometry does not exist
    [InlineData("58P01")] // undefined_file: could not access the postgis-3 library
    [InlineData("28P01")] // invalid_password: misconfiguration, never an outage
    [InlineData("3D000")] // invalid_catalog_name: database does not exist
    public void IsTransient_WithIncompatibilityOrMisconfigurationSqlState_ReturnsFalse(string sqlState)
    {
        PostgresPreflightFailureClassifier.IsTransient(BuildPostgresException(sqlState)).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void IsTransient_WithNpgsqlTimeout_ReturnsTrue()
    {
        var timeout = new NpgsqlException(
            "Exception while connecting",
            new TimeoutException("Timeout during connection attempt"));

        PostgresPreflightFailureClassifier.IsTransient(timeout).Should().BeTrue();
        PostgresPreflightFailureClassifier.Describe(timeout).Should().Be("timeout");
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void IsTransient_WithNpgsqlStreamFailure_UsesNpgsqlTransientFlag()
    {
        var streamFailure = new NpgsqlException(
            "Exception while reading from stream",
            new IOException("Unable to read data from the transport connection"));

        streamFailure.IsTransient.Should().BeTrue();
        PostgresPreflightFailureClassifier.IsTransient(streamFailure).Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void IsTransient_WithPermanentNpgsqlFailure_ReturnsFalse()
    {
        // TLS, certificate, and protocol failures are a base NpgsqlException with no SQLSTATE
        // and IsTransient == false. They must fail startup instead of degrading forever.
        var permanent = new NpgsqlException(
            "The remote certificate was rejected by the provided RemoteCertificateValidationCallback.");
        var wrapped = new InvalidOperationException("compatibility probe failed", permanent);

        permanent.IsTransient.Should().BeFalse();
        PostgresPreflightFailureClassifier.IsTransient(permanent).Should().BeFalse();
        PostgresPreflightFailureClassifier.IsTransient(wrapped).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void IsTransient_WithSqlStateInsideNpgsqlException_UsesTheServerCode()
    {
        var exhausted = new NpgsqlException("Failed to connect", BuildPostgresException("53300"));
        var rejected = new NpgsqlException("Failed to connect", BuildPostgresException("28P01"));

        PostgresPreflightFailureClassifier.IsTransient(exhausted).Should().BeTrue();
        PostgresPreflightFailureClassifier.IsTransient(rejected).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Describe_WithSlotExhaustion_NamesSqlStateClassOnly()
    {
        var exhausted = new NpgsqlException(
            "Failed to connect to db.internal.example:5432 with Password=hunter2",
            BuildPostgresException("53300"));

        var description = PostgresPreflightFailureClassifier.Describe(exhausted);

        description.Should().Be(SlotsExhaustedClass);
        description.Should().NotContain("example").And.NotContain("hunter2");
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Describe_WithSocketFailure_OmitsProviderMessage()
    {
        var refused = new NpgsqlException(
            "Failed to connect to 10.0.1.5:5432",
            new SocketException((int)SocketError.ConnectionRefused));

        PostgresPreflightFailureClassifier.IsTransient(refused).Should().BeTrue();
        PostgresPreflightFailureClassifier.Describe(refused).Should().Be("socket error (ConnectionRefused)");
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Unavailable_IsNotCompatibleButIsTransient()
    {
        var result = DatabaseCompatibilityResult.Unavailable(SlotsExhaustedClass);

        result.IsCompatible.Should().BeFalse();
        result.IsTransientFailure.Should().BeTrue();
        result.FailureClass.Should().Be(SlotsExhaustedClass);
        result.ErrorMessage.Should().Contain("53300");
        DatabaseCompatibilityResult.Incompatible("PostGIS extension is not installed.")
            .IsTransientFailure.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenStillBusy_StopsAfterTwoRetries()
    {
        var checker = Checker(DatabaseCompatibilityResult.Unavailable(SlotsExhaustedClass));
        var delays = new List<TimeSpan>();

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry(delays, TimeSpan.FromSeconds(60)), CancellationToken.None);

        result.IsTransientFailure.Should().BeTrue();
        await checker.Received(3).CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        delays.Should().Equal(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenTransientThenCompatible_ReturnsCompatible()
    {
        var checker = Substitute.For<IDatabaseCompatibilityChecker>();
        checker.CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(
                DatabaseCompatibilityResult.Unavailable(SlotsExhaustedClass),
                Compatible());

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry([], TimeSpan.Zero), CancellationToken.None);

        result.IsCompatible.Should().BeTrue();
        await checker.Received(2).CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenIncompatible_DoesNotRetry()
    {
        var checker = Checker(DatabaseCompatibilityResult.Incompatible("PostGIS extension is not installed."));

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry([], TimeSpan.FromSeconds(60)), CancellationToken.None);

        result.IsCompatible.Should().BeFalse();
        result.IsTransientFailure.Should().BeFalse();
        await checker.Received(1).CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenDatabaseStillRefusing_WaitsWithBackoffUpToTheStartingWait()
    {
        var checker = Checker(Refused());
        var delays = new List<TimeSpan>();

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry(delays, TimeSpan.FromSeconds(60)), CancellationToken.None);

        result.CauseClass.Should().Be(DatabasePreflightCauseClasses.ConnectionRefused);
        var startingDelays = delays.SkipLast(StartupDatabasePreflight.TransientRetryDelays.Count).ToList();
        startingDelays.Should().StartWith([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
        startingDelays.Should().OnlyContain(delay => delay <= StartupPreflightRetry.DatabaseStartingMaxDelay);
        startingDelays.Aggregate(TimeSpan.Zero, (total, delay) => total + delay).Should().Be(TimeSpan.FromSeconds(60));
        delays.TakeLast(2).Should().Equal(StartupDatabasePreflight.TransientRetryDelays);
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenDatabaseFinishesStarting_ReturnsCompatibleAndLogsEachAttempt()
    {
        var starting = DatabaseCompatibilityResult.Unavailable(
            "SQLSTATE 57P03 (class 57)", BuildPostgresException("57P03"));
        var checker = Substitute.For<IDatabaseCompatibilityChecker>();
        checker.CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Refused(), Refused(), starting, Compatible());
        var attempts = new List<StartupPreflightAttempt>();

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker),
            Retry([], TimeSpan.FromSeconds(60)) with { OnRetry = attempts.Add },
            CancellationToken.None);

        result.IsCompatible.Should().BeTrue();
        attempts.Select(attempt => attempt.Attempt).Should().Equal(1, 2, 3);
        attempts[2].Cause.Should().Contain("57P03");
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenStartingWaitIsZero_RetriesLikeABusyDatabase()
    {
        var checker = Checker(Refused());
        var delays = new List<TimeSpan>();

        var result = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry(delays, TimeSpan.Zero), CancellationToken.None);

        result.IsTransientFailure.Should().BeTrue();
        delays.Should().Equal(StartupDatabasePreflight.TransientRetryDelays);
        await checker.Received(3).CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public async Task CheckWithBoundedRetry_WhenAuthenticationFails_DoesNotWait()
    {
        var checker = Checker(DatabaseCompatibilityResult.Incompatible("password authentication failed"));

        await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
            Check(checker), Retry([], TimeSpan.FromSeconds(60)), CancellationToken.None);

        await checker.Received(1).CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static IDatabaseCompatibilityChecker Checker(DatabaseCompatibilityResult result)
    {
        var checker = Substitute.For<IDatabaseCompatibilityChecker>();
        checker.CheckCompatibilityAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(result);
        return checker;
    }

    private static Func<CancellationToken, Task<DatabaseCompatibilityResult>> Check(IDatabaseCompatibilityChecker checker)
        => token => checker.CheckCompatibilityAsync("Host=unused", token);

    private static StartupPreflightRetry Retry(List<TimeSpan> delays, TimeSpan databaseStartingWait)
        => new(StartupDatabasePreflight.TransientRetryDelays, databaseStartingWait, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

    private static DatabaseCompatibilityResult Refused()
        => DatabaseCompatibilityResult.Unavailable(
            "socket error (ConnectionRefused)", causeClass: DatabasePreflightCauseClasses.ConnectionRefused);

    private static DatabaseCompatibilityResult Compatible()
        => DatabaseCompatibilityResult.Compatible("PostgreSQL 15.17", "3.4.6", null, ["postgis"]);

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData("honua-api", null, null, true)]      // Lambda, operator silent: degrade
    [InlineData("honua-api", "false", null, false)]  // Lambda, explicit config: honoured
    [InlineData("honua-api", null, "false", false)]  // Lambda, explicit env override: honoured
    [InlineData(null, null, null, false)]            // long-lived host: fail fast (default)
    public void ApplyServerlessDefault_EnablesDegradedStartOnlyOnLambdaWhenUnset(
        string? lambdaFunctionName,
        string? configured,
        string? environmentOverride,
        bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [StartupDatabasePreflight.AwsLambdaFunctionNameKey] = lambdaFunctionName,
                [StartupDatabasePreflight.DegradedStartKey] = configured,
                [StartupDatabasePreflight.DegradedStartEnvironmentKey] = environmentOverride,
            })
            .Build();
        var bound = new StartupResilienceOptions
        {
            DegradedStartEnabled = bool.TryParse(configured ?? environmentOverride, out var value) && value,
        };

        StartupDatabasePreflight.ApplyServerlessDefault(bound, configuration)
            .DegradedStartEnabled.Should().Be(expected);
    }

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData(true, "true", null, null, true)]
    [InlineData(true, "true", "false", null, false)]
    [InlineData(true, "true", null, "false", false)]
    [InlineData(true, "true", "true", null, true)]
    [InlineData(true, "false", null, null, false)]
    [InlineData(true, null, null, null, false)]
    [InlineData(true, "invalid", null, null, false)]
    [InlineData(false, "true", null, null, false)]
    public void DevelopmentContainerDefault_RecoversOnlyTheLocalProfileAndHonorsExplicitSettings(
        bool isDevelopment, string? container, string? configured, string? environmentOverride, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StartupDatabasePreflight.RunningInContainerKey] = container,
            [StartupDatabasePreflight.DegradedStartKey] = configured,
            [StartupDatabasePreflight.DegradedStartEnvironmentKey] = environmentOverride
        }).Build();
        var bound = new StartupResilienceOptions
        {
            DegradedStartEnabled = bool.TryParse(environmentOverride ?? configured, out var enabled) && enabled
        };

        StartupDatabasePreflight.ApplyDevelopmentContainerDefault(bound, configuration, isDevelopment)
            .DegradedStartEnabled.Should().Be(expected);
    }

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData("28P01", DatabasePreflightCauseClasses.Auth)]                   // invalid_password
    [InlineData("28000", DatabasePreflightCauseClasses.Auth)]                   // invalid_authorization_specification
    [InlineData("08001", DatabasePreflightCauseClasses.ConnectionRefused)]      // sqlclient_unable_to_establish_sqlconnection
    [InlineData("08004", DatabasePreflightCauseClasses.ConnectionRefused)]      // server rejected the connection
    [InlineData("53300", DatabasePreflightCauseClasses.ConnectionUnavailable)]  // too_many_connections
    [InlineData("57P03", DatabasePreflightCauseClasses.ConnectionUnavailable)]  // cannot_connect_now
    [InlineData("08006", DatabasePreflightCauseClasses.ConnectionUnavailable)]  // connection_failure
    [InlineData("0A000", DatabasePreflightCauseClasses.IncompatibleDatabase)]   // PostGIS library mismatch
    [InlineData("42704", DatabasePreflightCauseClasses.IncompatibleDatabase)]   // type geometry does not exist
    public void Classify_WithServerSqlState_NamesTheCauseClass(string sqlState, string expected)
    {
        var wrapped = new NpgsqlException("Failed to connect", BuildPostgresException(sqlState));

        PostgresPreflightFailureClassifier.Classify(BuildPostgresException(sqlState)).Should().Be(expected);
        PostgresPreflightFailureClassifier.Classify(wrapped).Should().Be(expected);
        DatabasePreflightCauseClasses.IsDegradable(expected)
            .Should().Be(expected != DatabasePreflightCauseClasses.IncompatibleDatabase);
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Classify_WithNpgsqlPoolExhausted_IsConnectionBorrowTimeout()
    {
        var exhausted = new NpgsqlException(
            "The connection pool has been exhausted, either raise 'Max Pool Size' (currently 10) or 'Timeout' (currently 15 seconds) in your connection string.",
            new TimeoutException("The operation has timed out."));

        PostgresPreflightFailureClassifier.Classify(exhausted)
            .Should().Be(DatabasePreflightCauseClasses.ConnectionBorrowTimeout);
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Classify_WithRdsProxyBorrowTimeout_IsBorrowTimeoutWhateverTheSqlState()
    {
        // RDS Proxy answers a borrow-queue timeout with an error the SQLSTATE rules alone would call
        // incompatible; that is what logged "Database compatibility check failed" in run 38192851328.
        var proxy = new NpgsqlException(
            "Failed to connect",
            new PostgresException(
                messageText: "Timed-out waiting to acquire database connection",
                severity: "FATAL",
                invariantSeverity: "FATAL",
                sqlState: "XX000"));

        PostgresPreflightFailureClassifier.IsTransient(proxy).Should().BeFalse();
        PostgresPreflightFailureClassifier.Classify(proxy)
            .Should().Be(DatabasePreflightCauseClasses.ConnectionBorrowTimeout);
    }

    [UnitTheory]
    [Operation(Operations.HealthCheck)]
    [InlineData(SocketError.ConnectionRefused, DatabasePreflightCauseClasses.ConnectionRefused)]
    [InlineData(SocketError.HostNotFound, DatabasePreflightCauseClasses.ConnectionRefused)]
    [InlineData(SocketError.HostUnreachable, DatabasePreflightCauseClasses.ConnectionRefused)]
    [InlineData(SocketError.TimedOut, DatabasePreflightCauseClasses.ConnectionUnavailable)]
    public void Classify_WithSocketFailure_SeparatesRefusedFromOtherOutages(SocketError error, string expected)
    {
        var failure = new NpgsqlException("Failed to connect to 10.0.1.5:5432", new SocketException((int)error));

        PostgresPreflightFailureClassifier.Classify(failure).Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Classify_WithPermanentTlsFailure_StaysIncompatibleAndFatal()
    {
        var permanent = new NpgsqlException(
            "The remote certificate was rejected by the provided RemoteCertificateValidationCallback.");

        PostgresPreflightFailureClassifier.Classify(permanent)
            .Should().Be(DatabasePreflightCauseClasses.IncompatibleDatabase);
        DatabasePreflightCauseClasses.IsDegradable(DatabasePreflightCauseClasses.IncompatibleDatabase).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.HealthCheck)]
    public void Results_CarryTheCauseClass_InTheMessageAndTheReadinessReason()
    {
        var borrow = DatabaseCompatibilityResult.Unavailable(
            "timeout", error: null, causeClass: DatabasePreflightCauseClasses.ConnectionBorrowTimeout);

        borrow.CauseClass.Should().Be(DatabasePreflightCauseClasses.ConnectionBorrowTimeout);
        borrow.ErrorMessage.Should().Contain("connection-borrow-timeout")
            .And.NotContain("Database compatibility check failed");
        StartupDatabasePreflight.DescribeCause(borrow).Should().Be("connection-borrow-timeout (timeout)");
        DatabaseCompatibilityResult.Unavailable(SlotsExhaustedClass).CauseClass
            .Should().Be(DatabasePreflightCauseClasses.ConnectionUnavailable);
        DatabaseCompatibilityResult.Incompatible("PostGIS extension is not installed.").CauseClass
            .Should().Be(DatabasePreflightCauseClasses.IncompatibleDatabase);
    }

    private static PostgresException BuildPostgresException(string sqlState)
        => new(
            messageText: "test",
            severity: "FATAL",
            invariantSeverity: "FATAL",
            sqlState: sqlState);
}
