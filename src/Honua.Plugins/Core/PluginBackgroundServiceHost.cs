// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Plugins;

internal sealed partial class PluginBackgroundServiceHost : IHostedService
{
    private const string ExtensionPoint = "background";

    private readonly IPluginBackgroundService[]? _eagerServices;
    private readonly IServiceProvider? _rootServices;
    private readonly ILicenseEntitlementService _licensing;
    private readonly ILicenseOperationPolicy? _operationPolicy;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<PluginOptions>? _optionsMonitor;
    private readonly ILogger<PluginBackgroundServiceHost> _logger;
    private readonly bool _enabledByConfig;
    private readonly List<Task> _runners = [];
    private IDisposable? _optionsChangeSubscription;

    // Not a `using` field: this token source's lifetime spans the host's StartAsync/StopAsync
    // pair (IHostedService lifecycle), not a single method scope, so it is disposed explicitly
    // in StopAsync's finally block rather than via a using declaration.
    private CancellationTokenSource? _stoppingCts;

    internal PluginBackgroundServiceHost(IServiceProvider rootServices)
    {
        _rootServices = rootServices ?? throw new ArgumentNullException(nameof(rootServices));
        _licensing = rootServices.GetRequiredService<ILicenseEntitlementService>();
        _operationPolicy = rootServices.GetService<ILicenseOperationPolicy>()
            ?? _licensing as ILicenseOperationPolicy;
        _scopeFactory = rootServices.GetRequiredService<IServiceScopeFactory>();
        _optionsMonitor = rootServices.GetService<IOptionsMonitor<PluginOptions>>();
        _enabledByConfig = (_optionsMonitor?.CurrentValue
            ?? rootServices.GetService<IOptions<PluginOptions>>()?.Value)?.Enabled ?? true;
        _logger = rootServices.GetRequiredService<ILogger<PluginBackgroundServiceHost>>();
    }

    public PluginBackgroundServiceHost(
        IEnumerable<IPluginBackgroundService> services,
        ILicenseEntitlementService licensing,
        IServiceScopeFactory scopeFactory,
        IOptions<PluginOptions> options,
        ILogger<PluginBackgroundServiceHost> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _eagerServices = [.. services];
        _licensing = licensing ?? throw new ArgumentNullException(nameof(licensing));
        _operationPolicy = licensing as ILicenseOperationPolicy;
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _enabledByConfig = options.Value.Enabled;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabledAndEntitled())
        {
            var registeredCount = _eagerServices?.Length
                ?? _rootServices?.GetService<PluginCatalog>()?.Plugins.Count(static p => p.ProvidesBackgroundService)
                ?? 0;
            if (registeredCount > 0)
            {
                Log.NotStarted(_logger, registeredCount);
            }

            return Task.CompletedTask;
        }

        var services = _eagerServices ?? [.. _rootServices!.GetServices<IPluginBackgroundService>()];
        if (services.Length == 0)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Keep background services running until host StopAsync, license expiry/revocation, or
        // kill-switch disable; do not link _stoppingCts to the startup-timeout token.
        var licenseCancellation = ResolveLicenseOperationCancellation();
        _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(licenseCancellation);
        _optionsChangeSubscription = _optionsMonitor?.OnChange(HandleOptionsChanged);
        foreach (var service in services)
        {
            _runners.Add(RunIsolatedAsync(service, _stoppingCts.Token));
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        DeferredDisposal.Dispose(_optionsChangeSubscription);
        _optionsChangeSubscription = null;
        if (_stoppingCts is null)
        {
            return;
        }

        await _stoppingCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_runners).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown deadline reached; runners observed cancellation or are abandoned.
        }
        finally
        {
            DeferredDisposal.Dispose(_stoppingCts);
            _stoppingCts = null;
        }
    }

    private bool IsEnabledAndEntitled()
    {
        var enabled = _optionsMonitor?.CurrentValue.Enabled ?? _enabledByConfig;
        return enabled && _licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive;
    }

    private CancellationToken ResolveLicenseOperationCancellation()
    {
        if (_operationPolicy is { } direct)
        {
            return direct.OperationCancellation;
        }

        using var scope = _scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<ILicenseOperationPolicy>()?.OperationCancellation
            ?? CancellationToken.None;
    }

    private void HandleOptionsChanged(PluginOptions updated)
    {
        if (!updated.Enabled)
        {
            try
            {
                _stoppingCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Host already stopped.
            }
        }
    }

    private async Task RunIsolatedAsync(IPluginBackgroundService service, CancellationToken stoppingToken)
    {
        var pluginId = PluginIdOf(service);
        Log.Starting(_logger, pluginId);
        await AuditAsync(
            (auditLog, ct) => PluginExecutionAudit.RecordBackgroundStartedAsync(auditLog, pluginId, ct),
            stoppingToken).ConfigureAwait(false);

        using var measure = PluginMetrics.Measure(pluginId, ExtensionPoint);
        try
        {
            await service.ExecuteAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Failure isolation: a faulting background service is logged and disabled, never
            // propagated to the host (which would tear down the process).
            measure.MarkFailed();
            Log.Faulted(_logger, pluginId, ex);
            await AuditAsync(
                (auditLog, ct) => PluginExecutionAudit.RecordBackgroundFaultedAsync(auditLog, pluginId, ct),
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    // Background services are hosted as a singleton, so the scoped IAuditLog (PostgresAuditLog needs
    // a per-operation DB connection) is resolved from a transient scope per audit write rather than
    // captured as a captive dependency.
    private async Task AuditAsync(Func<IAuditLog, CancellationToken, Task> record, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog>();
            await record(auditLog, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Auditing a background-service lifecycle transition must never crash the host.
        }
    }

    private static string PluginIdOf(object instance)
    {
        var type = instance.GetType();
        return type.GetCustomAttribute<PluginAttribute>()?.Id ?? type.FullName ?? type.Name;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9320, Level = LogLevel.Information,
            Message = "Plugin background service '{PluginId}' starting.")]
        public static partial void Starting(ILogger logger, string pluginId);

        [LoggerMessage(EventId = 9321, Level = LogLevel.Error,
            Message = "Plugin background service '{PluginId}' faulted and was disabled.")]
        public static partial void Faulted(ILogger logger, string pluginId, Exception exception);

        [LoggerMessage(EventId = 9322, Level = LogLevel.Warning,
            Message = "{ServiceCount} plugin background service(s) not started: plugin SDK disabled or unlicensed.")]
        public static partial void NotStarted(ILogger logger, int serviceCount);
    }
}
