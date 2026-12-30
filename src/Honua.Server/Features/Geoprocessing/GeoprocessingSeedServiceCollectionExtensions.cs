// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Features.Geoprocessing;

internal static class GeoprocessingSeedServiceCollectionExtensions
{
    public static IServiceCollection AddGeoprocessingDefaultServiceSeeding(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddScoped<GeoprocessingServiceSeeder>();
        services.AddSingleton<GeoprocessingSeedHostedService>();
        services.AddHostedService(static sp => sp.GetRequiredService<GeoprocessingSeedHostedService>());
        services.AddSingleton(static sp => new DeferredDatabaseRecoveryCheck(
            ct => sp.GetRequiredService<GeoprocessingSeedHostedService>().TrySeedAfterRecoveryAsync(ct)));

        return services;
    }
}

internal static class GeoprocessingSeedConfiguration
{
    public const string SectionName = "Geoprocessing";

    public static bool SeedDefaultService(IConfiguration configuration)
    {
        var sectionValue = configuration[$"{SectionName}:SeedDefaultService"];
        var envValue = configuration["HONUA_GEOPROCESSING_SEED_DEFAULT_SERVICE"];
        var value = !string.IsNullOrWhiteSpace(sectionValue) ? sectionValue : envValue;

        // Default ON: only an explicit "false" disables seeding.
        return string.IsNullOrWhiteSpace(value) || !bool.TryParse(value, out var parsed) || parsed;
    }
}

// A failure to seed the sample service is logged and retried asynchronously so it never blocks host startup.
internal sealed partial class GeoprocessingSeedHostedService(
    IServiceProvider serviceProvider,
    IConfiguration configuration,
    ILogger<GeoprocessingSeedHostedService> logger) : IHostedService, IDisposable
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private const int MaxRetryAttempts = 10;

    private readonly CancellationTokenSource _shutdownCts = new();
    private Task? _retryTask;
    private int _completed;
    private int _disposed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!GeoprocessingSeedConfiguration.SeedDefaultService(configuration))
        {
            return;
        }

        if (await TrySeedOnceAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        _retryTask = RetryInBackgroundAsync(_shutdownCts.Token);
    }

    internal async Task TrySeedAfterRecoveryAsync(CancellationToken cancellationToken)
    {
        if (!GeoprocessingSeedConfiguration.SeedDefaultService(configuration) ||
            Volatile.Read(ref _completed) == 1)
        {
            return;
        }

        await TrySeedOnceAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            await _shutdownCts.CancelAsync().ConfigureAwait(false);
        }

        if (_retryTask is not { } retryTask)
        {
            return;
        }

        try
        {
            await retryTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when shutdown cancels the background retry loop.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _shutdownCts.Cancel();
            _shutdownCts.Dispose();
        }
    }

    private async Task RetryInBackgroundAsync(CancellationToken stoppingToken)
    {
        var delay = InitialRetryDelay;
        for (var attempt = 1; attempt <= MaxRetryAttempts && !stoppingToken.IsCancellationRequested; attempt++)
        {
            if (!await TryDelayAsync(delay, stoppingToken).ConfigureAwait(false))
            {
                return;
            }

            if (await TrySeedOnceIgnoringCancellationAsync(stoppingToken).ConfigureAwait(false))
            {
                return;
            }

            var nextMs = Math.Min(delay.TotalMilliseconds * 2, MaxRetryDelay.TotalMilliseconds);
            delay = TimeSpan.FromMilliseconds(nextMs);
        }
    }

    private static async Task<bool> TryDelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> TrySeedOnceIgnoringCancellationAsync(CancellationToken stoppingToken)
    {
        try
        {
            return await TrySeedOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private async Task<bool> TrySeedOnceAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _completed) == 1)
        {
            return true;
        }

        try
        {
            using var scope = serviceProvider.CreateScope();
            var seeder = scope.ServiceProvider.GetRequiredService<GeoprocessingServiceSeeder>();
            await seeder.EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _completed, 1);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: seeding is a best-effort startup convenience;
        // any failure must not block host startup or database recovery readiness.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.SeedFailed(logger, ex);
            return false;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9732, LogLevel.Warning,
            "Default geoprocessing GPServer service seed failed; publish a service to enable GPServer")]
        public static partial void SeedFailed(ILogger logger, Exception exception);
    }
}
