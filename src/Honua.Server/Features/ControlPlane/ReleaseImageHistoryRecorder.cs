// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;
using Npgsql;

namespace Honua.ControlPlane;

internal sealed partial class ReleaseImageHistoryRecorder(
    IServiceProvider services,
    IConfiguration configuration,
    ILogger<ReleaseImageHistoryRecorder> logger) : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var image = configuration["Deployment:ImageUri"];
        if (!ReleaseImageDigest.TryParse(image, out _, out _)
            || services.GetService<NpgsqlDataSource>() is not { } dataSource)
        {
            return;
        }

        var observation = new ReleaseImageObservation(image!,
            new DeploymentIdentity(configuration).ReleaseVersion, DateTimeOffset.UtcNow);
        var history = new PostgresReleaseImageHistory(dataSource);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await history.RecordAsync(observation, stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                Log.RecordUnavailable(logger, exception);
            }
            await Task.Delay(RetryInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 10322, Level = LogLevel.Warning,
            Message = "The running immutable release image could not be recorded; startup recording will retry.")]
        public static partial void RecordUnavailable(ILogger logger, Exception exception);
    }
}
