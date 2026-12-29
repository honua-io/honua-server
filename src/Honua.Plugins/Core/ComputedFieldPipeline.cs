// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Plugins;

internal sealed partial class ComputedFieldPipeline : IComputedFieldPipeline
{
    private const string ExtensionPoint = "compute";

    private readonly IServiceProvider? _services;
    private readonly PluginCatalog? _catalog;
    private readonly IOptionsMonitor<PluginOptions>? _optionsMonitor;
    private IComputedFieldProvider[]? _providers;
    private readonly ILicenseEntitlementService _licensing;
    private readonly ILogger<ComputedFieldPipeline> _logger;
    private readonly bool _enabledByConfig;
    private readonly PluginCircuitBreaker _circuitBreaker = new();

    internal ComputedFieldPipeline(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _catalog = services.GetService<PluginCatalog>();
        _optionsMonitor = services.GetService<IOptionsMonitor<PluginOptions>>();
        _licensing = services.GetRequiredService<ILicenseEntitlementService>();
        _logger = services.GetRequiredService<ILogger<ComputedFieldPipeline>>();
        _enabledByConfig = (_optionsMonitor?.CurrentValue
            ?? services.GetService<IOptions<PluginOptions>>()?.Value)?.Enabled ?? true;
    }

    public ComputedFieldPipeline(
        IEnumerable<IComputedFieldProvider> providers,
        ILicenseEntitlementService licensing,
        IOptions<PluginOptions> options,
        ILogger<ComputedFieldPipeline> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _providers = OrderByPluginId(providers);
        _licensing = licensing ?? throw new ArgumentNullException(nameof(licensing));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _enabledByConfig = options.Value.Enabled;
    }

    public bool HasComputedFields
    {
        get
        {
            if (!(_optionsMonitor?.CurrentValue.Enabled ?? _enabledByConfig))
            {
                return false;
            }

            if (_providers is { } loaded)
            {
                return loaded.Length > 0;
            }

            return _catalog?.Plugins.Any(static p => p.ProvidesComputedField) ?? false;
        }
    }

    public async ValueTask<Feature> ProjectAsync(
        Feature feature,
        ComputedFieldContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!HasComputedFields || !_licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive)
        {
            return feature;
        }

        var providers = ResolveProviders();
        if (providers.Length == 0)
        {
            return feature;
        }

        var attributes = feature.Attributes;
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pluginId = PluginIdOf(provider);

            // Skip providers whose breaker is currently tripped open: a repeatedly-faulting
            // computed field is parked (auto-disabled) until the cooldown allows a half-open retry.
            if (!_circuitBreaker.IsAllowed(pluginId))
            {
                continue;
            }

            using var measure = PluginMetrics.Measure(pluginId, ExtensionPoint);
            try
            {
                var value = await provider.ComputeAsync(feature, context, cancellationToken).ConfigureAwait(false);
                attributes = attributes.SetItem(provider.FieldName, value);
                if (_circuitBreaker.RecordSuccess(pluginId))
                {
                    Log.ComputeRecovered(_logger, pluginId, provider.FieldName);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Computed fields are best-effort on the read path: isolate and omit.
                measure.MarkFailed();
                Log.ComputeFailed(_logger, pluginId, provider.FieldName, context.ServiceId, context.LayerId, ex);
                if (_circuitBreaker.RecordFailure(pluginId))
                {
                    Log.ComputeAutoDisabled(_logger, pluginId, provider.FieldName);
                }
            }
        }

        return ReferenceEquals(attributes, feature.Attributes)
            ? feature
            : feature with { Attributes = attributes };
    }

    private IComputedFieldProvider[] ResolveProviders()
        => _providers ??= OrderByPluginId(_services!.GetServices<IComputedFieldProvider>());

    private static IComputedFieldProvider[] OrderByPluginId(IEnumerable<IComputedFieldProvider> instances)
        => [.. instances.OrderBy(PluginIdOf, StringComparer.Ordinal)];

    private static string PluginIdOf(object instance)
    {
        var type = instance.GetType();
        return type.GetCustomAttribute<PluginAttribute>()?.Id ?? type.FullName ?? type.Name;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9310, Level = LogLevel.Error,
            Message = "Plugin computed-field provider '{PluginId}' failed computing '{FieldName}' for service {ServiceId} layer {LayerId}; field omitted.")]
        public static partial void ComputeFailed(ILogger logger, string pluginId, string fieldName, string serviceId, int layerId, Exception exception);

        [LoggerMessage(EventId = 9311, Level = LogLevel.Warning,
            Message = "Plugin computed-field provider '{PluginId}' ('{FieldName}') auto-disabled after repeated failures; it will be retried after a cooldown.")]
        public static partial void ComputeAutoDisabled(ILogger logger, string pluginId, string fieldName);

        [LoggerMessage(EventId = 9312, Level = LogLevel.Information,
            Message = "Plugin computed-field provider '{PluginId}' ('{FieldName}') recovered and was re-enabled.")]
        public static partial void ComputeRecovered(ILogger logger, string pluginId, string fieldName);
    }
}
