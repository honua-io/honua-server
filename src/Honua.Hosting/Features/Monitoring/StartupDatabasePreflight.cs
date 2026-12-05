// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed record StartupPreflightAttempt(int Attempt, TimeSpan Delay, string Cause);

internal sealed record StartupPreflightRetry(
    IReadOnlyList<TimeSpan> TransientRetryDelays,
    TimeSpan DatabaseStartingWait,
    Func<TimeSpan, CancellationToken, Task> Delay)
{
    internal static readonly TimeSpan DatabaseStartingMaxDelay = TimeSpan.FromSeconds(5);

    internal Action<StartupPreflightAttempt> OnRetry { get; init; } = static _ => { };

    internal TimeProvider Clock { get; init; } = TimeProvider.System;
}

// A busy database (no free slots, timeouts) is retried a bounded number of times, because an unbounded retry on Lambda
// holds a connection slot while the pool is already exhausted. A database that refuses connections or is still starting
// up holds no slot, so it is first retried with backoff for the configured starting wait.
internal static class StartupDatabasePreflight
{
    private const string CannotConnectNowSqlState = "57P03";

    private static readonly TimeSpan DatabaseStartingFirstDelay = TimeSpan.FromMilliseconds(500);

    internal const string DegradedStartKey = StartupResilienceOptions.SectionName + ":DegradedStartEnabled";

    internal const string DegradedStartEnvironmentKey = "HONUA_DB_DEGRADED_START";

    internal const string AwsLambdaFunctionNameKey = "AWS_LAMBDA_FUNCTION_NAME";

    internal const string RunningInContainerKey = "DOTNET_RUNNING_IN_CONTAINER";

    internal static readonly IReadOnlyList<TimeSpan> TransientRetryDelays =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
    ];

    // Lambda defaults to a degraded start so an init failure does not become a crash loop; an explicit false stays fail-fast.
    public static StartupResilienceOptions ApplyServerlessDefault(
        StartupResilienceOptions options,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        if (IsExplicitlyConfigured(configuration) || string.IsNullOrWhiteSpace(configuration[AwsLambdaFunctionNameKey]))
        {
            return options;
        }

        return options with { DegradedStartEnabled = true };
    }

    public static StartupResilienceOptions ApplyDevelopmentContainerDefault(
        StartupResilienceOptions options,
        IConfiguration configuration,
        bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!isDevelopment || IsExplicitlyConfigured(configuration)
            || !bool.TryParse(configuration[RunningInContainerKey], out var inContainer) || !inContainer)
        {
            return options;
        }

        return options with { DegradedStartEnabled = true };
    }

    private static bool IsExplicitlyConfigured(IConfiguration configuration)
        => !string.IsNullOrWhiteSpace(configuration[DegradedStartKey])
            || !string.IsNullOrWhiteSpace(configuration[DegradedStartEnvironmentKey]);

    // An explicit recovery setting fails fast, including an explicit false in Development; only an unconfigured local Development path stays permissive.
    public static bool ShouldFailStartup(StartupResilienceOptions options, IConfiguration configuration, bool isDevelopment)
        => !isDevelopment || options.DegradedStartEnabled || IsExplicitlyConfigured(configuration);

    public static async Task<DatabaseCompatibilityResult> CheckWithBoundedRetryAsync(
        Func<CancellationToken, Task<DatabaseCompatibilityResult>> check,
        StartupPreflightRetry retry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(retry);

        var result = await check(cancellationToken).ConfigureAwait(false);
        var budget = new RetryBudget(retry);
        while (result.IsTransientFailure && budget.Next(result) is { } delay)
        {
            retry.OnRetry(new StartupPreflightAttempt(budget.Attempts, delay, DescribeCause(result)));
            await retry.Delay(delay, cancellationToken).ConfigureAwait(false);
            result = await check(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public static bool IsDatabaseStarting(DatabaseCompatibilityResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.CauseClass == DatabasePreflightCauseClasses.ConnectionRefused)
        {
            return true;
        }

        for (var current = result.Error; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: CannotConnectNowSqlState })
            {
                return true;
            }
        }

        return false;
    }

    // Once the starting wait is spent, the database gets the same short retries as a busy one.
    private sealed class RetryBudget(StartupPreflightRetry retry)
    {
        private readonly long _startedAt = retry.Clock.GetTimestamp();
        private int _busyRetries;
        private int _startingRetries;
        private TimeSpan _waitedForStart;

        public int Attempts => _busyRetries + _startingRetries;

        public TimeSpan? Next(DatabaseCompatibilityResult result)
        {
            var waited = Max(_waitedForStart, retry.Clock.GetElapsedTime(_startedAt));
            var remaining = retry.DatabaseStartingWait - waited;
            if (IsDatabaseStarting(result) && remaining > TimeSpan.Zero)
            {
                var delay = Min(StartingBackoff(_startingRetries++), remaining);
                _waitedForStart += delay;
                return delay;
            }

            return _busyRetries < retry.TransientRetryDelays.Count ? retry.TransientRetryDelays[_busyRetries++] : null;
        }
    }

    private static TimeSpan StartingBackoff(int retry)
    {
        var delay = DatabaseStartingFirstDelay * Math.Pow(2, Math.Min(retry, 8));
        return Min(delay, StartupPreflightRetry.DatabaseStartingMaxDelay);
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    public static string BuildReason(string phase, string failureClass) => phase + ": " + failureClass;

    public static string DescribeCause(DatabaseCompatibilityResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var causeClass = result.CauseClass ?? DatabasePreflightCauseClasses.ConnectionUnavailable;
        return causeClass + " (" + (result.FailureClass ?? "database unavailable") + ")";
    }

    public static string BuildSchemaFloorWarning(string reason)
        => "Database schema is behind this build and degraded-start is enabled (" + reason + "). "
            + "The process is starting WITHOUT a usable schema; /healthz/ready reports 503 schema-floor and "
            + "control-plane event endpoints answer 503 until the migrations are applied, and the schema "
            + "is re-checked in the background. Run the migration task for this release.";
}
