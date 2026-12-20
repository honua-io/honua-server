// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed class ConfigurationGenerationOptions
{
    public const string SectionName = "ConfigurationGeneration";

    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MinPollInterval = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan MaxPollInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromSeconds(30);

    public TimeSpan PollInterval { get; set; } = DefaultPollInterval;

    public TimeSpan StaleAfter { get; set; } = DefaultStaleAfter;

    public TimeSpan EffectivePollInterval()
    {
        if (PollInterval < MinPollInterval)
        {
            return MinPollInterval;
        }

        return PollInterval > MaxPollInterval ? MaxPollInterval : PollInterval;
    }

    // An observation is never trusted for less than two polls, so one slow poll does not send reads to the database.
    public TimeSpan EffectiveStaleAfter()
    {
        var floor = EffectivePollInterval() * 2;
        return StaleAfter < floor ? floor : StaleAfter;
    }
}

// Each task reads configuration_generation once per poll interval with one short query, which a
// transaction-mode pooler or RDS Proxy can serve from any pooled connection.
internal sealed partial class ConfigurationGenerationPollingService(
    IServiceProvider services,
    IOptions<ConfigurationGenerationOptions> options,
    ILogger<ConfigurationGenerationPollingService> logger) : BackgroundService
{
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<NpgsqlDataSource>() is null)
        {
            return;
        }

        var refresh = services.GetRequiredService<ConfigurationRuntimeRefresh>();
        var timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;
        using var timer = new PeriodicTimer(options.Value.EffectivePollInterval(), timeProvider);
        try
        {
            do
            {
                await PollOnceAsync(refresh, stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogPollingStopped(logger);
        }
    }

    private Task PollOnceAsync(ConfigurationRuntimeRefresh refresh, CancellationToken stoppingToken)
        => ExecutePollOnceAsync(refresh.RefreshAsync, stoppingToken);

    internal async Task ExecutePollOnceAsync(
        Func<CancellationToken, Task<long>> poll,
        CancellationToken stoppingToken)
    {
        try
        {
            _ = await poll(stoppingToken).ConfigureAwait(false);
            _failing = false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            && !(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            if (stoppingToken.IsCancellationRequested)
            {
                LogPollStoppedOnFailure(logger, exception);
                return;
            }

            if (!_failing)
            {
                LogPollFailed(logger, exception);
            }

            _failing = true;
        }
    }

    [LoggerMessage(EventId = 10430, Level = LogLevel.Warning,
        Message = "Configuration generation poll failed; this task keeps polling and logs again after the next success.")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10431, Level = LogLevel.Debug, Message = "Configuration generation polling stopped.")]
    private static partial void LogPollingStopped(ILogger logger);

    [LoggerMessage(EventId = 10432, Level = LogLevel.Debug,
        Message = "Configuration generation poll failed while stopping; ignoring shutdown error.")]
    private static partial void LogPollStoppedOnFailure(ILogger logger, Exception exception);
}
