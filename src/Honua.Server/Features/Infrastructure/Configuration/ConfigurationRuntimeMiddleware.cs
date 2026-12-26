// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Caching;
using Honua.Infrastructure.Models;
using Npgsql;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal static partial class ConfigurationRuntimeMiddleware
{
    private const string ServiceUnavailableDetail =
        "The service is temporarily unavailable. Please try again later.";
    private const int DefaultDatabaseOutageRetryAfterSeconds = 5;

    internal sealed class DatabaseOutageState
    {
        public int Active;
    }

    public static IApplicationBuilder UseSharedConfiguration(this IApplicationBuilder app)
    {
        if (!app.ApplicationServices.GetRequiredService<IServiceProviderIsService>()
            .IsService(typeof(NpgsqlDataSource)))
        {
            return app;
        }

        var logger = app.ApplicationServices.GetRequiredService<ILogger<ConfigurationRuntimeRefresh>>();
        var outage = new DatabaseOutageState();
        return app.Use(async (context, next) =>
        {
            if (IsExemptHealthPath(context.Request.Path))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (!await TryRefreshOrRejectAsync(context, (logger, outage)).ConfigureAwait(false))
            {
                return;
            }

            await next(context).ConfigureAwait(false);
        });
    }

    private static async Task<bool> TryRefreshOrRejectAsync(
        HttpContext context,
        (ILogger Logger, DatabaseOutageState Outage) state)
    {
        try
        {
            context.Items[RequestConfigurationGeneration.ContextKey] =
                await CaptureGenerationAsync(context).ConfigureAwait(false);
            // Query validation reads the runtime record count synchronously, so the settings follow
            // the generation before the request runs; an unchanged generation costs no database read.
            if (context.RequestServices.GetService<IRuntimeServerSettingsStore>() is { } serverSettings)
            {
                _ = await serverSettings.GetAsync(context.RequestAborted).ConfigureAwait(false);
            }

            RecordDatabaseRecovered(state.Logger, state.Outage);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            await HandleRefreshFailureAsync(context, state.Logger, (exception, state.Outage)).ConfigureAwait(false);
            return false;
        }
    }

    internal static void RecordDatabaseRecovered(ILogger logger, DatabaseOutageState outage)
    {
        if (Interlocked.Exchange(ref outage.Active, 0) == 1)
        {
            RefreshDatabaseRecovered(logger);
        }
    }

    // A read uses the generation this task's poller observed. A write, an admin request or a tool call
    // reads it from Postgres, so it acts on the configuration committed before it started on any task.
    private static Task<long> CaptureGenerationAsync(HttpContext context)
    {
        var refresh = context.RequestServices.GetRequiredService<ConfigurationRuntimeRefresh>();
        var requireCurrent = context.RequestServices.GetService<IMetadataGraphFreshnessRequirement>()?.RequireCurrentRevision ?? true;
        return requireCurrent
            ? refresh.RefreshAsync(context.RequestAborted)
            : refresh.GetCurrentGenerationAsync(context.RequestAborted);
    }

    internal static bool IsExemptHealthPath(PathString path)
        => path.Equals("/healthz/live", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/healthz/live/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/healthz/ready", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/healthz/ready/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/healthz/deep", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/healthz/deep/", StringComparison.OrdinalIgnoreCase);

    internal static Task HandleRefreshFailureAsync(
        HttpContext context,
        ILogger logger,
        (Exception Exception, DatabaseOutageState Outage) failure)
    {
        if (ExceptionMapper.IsTransientDatabaseFailure(failure.Exception))
        {
            if (Interlocked.Exchange(ref failure.Outage.Active, 1) == 0)
            {
                RefreshDatabaseUnavailable(logger, StartupDatabaseResilience.DescribeFailureClass(failure.Exception));
            }

            var retryAfter = ExceptionMapper.GetRetryAfterSeconds(failure.Exception) ?? DefaultDatabaseOutageRetryAfterSeconds;
            return StandardErrorHelpers.CreateConfigurationDatabaseUnavailable(context, retryAfter).ExecuteAsync(context);
        }

        RefreshFailed(logger, failure.Exception);
        return StandardErrorHelpers.CreateServiceUnavailable(
            context, ServiceUnavailableDetail, retryable: true).ExecuteAsync(context);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Shared authentication configuration could not be refreshed.")]
    private static partial void RefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shared configuration cannot be read from the database; outage started ({FailureClass}).")]
    private static partial void RefreshDatabaseUnavailable(ILogger logger, string failureClass);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shared configuration database outage ended.")]
    private static partial void RefreshDatabaseRecovered(ILogger logger);
}
