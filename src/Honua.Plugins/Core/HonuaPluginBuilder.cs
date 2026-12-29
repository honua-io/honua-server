// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Plugins;

internal sealed class HonuaPluginBuilder(IServiceCollection services) : IHonuaPluginBuilder
{
    private readonly IServiceCollection _services = services ?? throw new ArgumentNullException(nameof(services));
    private readonly List<PluginRegistration> _registrations = [];

    public IReadOnlyList<PluginRegistration> Registrations => _registrations;

    public IHonuaPluginBuilder Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPlugin>()
        where TPlugin : class
    {
        var type = typeof(TPlugin);

        var attribute = type.GetCustomAttribute<PluginAttribute>()
            ?? throw new InvalidOperationException(
                $"Plugin type '{type.FullName}' must be annotated with [Plugin(id, version)].");

        var manifest = PluginManifest.FromAttribute(attribute);

        var providesValidator = typeof(IFeatureValidator).IsAssignableFrom(type);
        var providesFieldValidator = typeof(IFieldValidator).IsAssignableFrom(type);
        var providesEditHook = typeof(IEditHook).IsAssignableFrom(type);
        var providesComputedField = typeof(IComputedFieldProvider).IsAssignableFrom(type);
        var providesBackgroundService = typeof(IPluginBackgroundService).IsAssignableFrom(type);
        var providesCustomEndpoint = typeof(ICustomEndpoint).IsAssignableFrom(type);
        var providesOutputFormat = typeof(IFeatureOutputFormat).IsAssignableFrom(type);
        var providesDataStore = typeof(IFeatureDataProvider).IsAssignableFrom(type);

        if (!providesValidator && !providesFieldValidator && !providesEditHook
            && !providesComputedField && !providesBackgroundService && !providesCustomEndpoint
            && !providesOutputFormat && !providesDataStore)
        {
            throw new InvalidOperationException(
                $"Plugin '{manifest.Id}' ({type.FullName}) must implement at least one extension point "
                + "(IFeatureValidator, IFieldValidator, IEditHook, IComputedFieldProvider, "
                + "IPluginBackgroundService, ICustomEndpoint, IFeatureOutputFormat, or "
                + "IFeatureDataProvider).");
        }

        EnforceCapabilities(manifest, providesBackgroundService, providesCustomEndpoint, providesOutputFormat, providesDataStore);

        if (_registrations.Exists(r => string.Equals(r.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"A plugin with id '{manifest.Id}' is already registered.");
        }

        // One concrete instance, shared across the extension-point interfaces it implements.
        _services.TryAddSingleton<TPlugin>();
        if (providesValidator)
        {
            _services.AddSingleton<IFeatureValidator>(sp => (IFeatureValidator)sp.GetRequiredService<TPlugin>());
        }

        if (providesFieldValidator)
        {
            _services.AddSingleton<IFieldValidator>(sp => (IFieldValidator)sp.GetRequiredService<TPlugin>());
        }

        if (providesEditHook)
        {
            _services.AddSingleton<IEditHook>(sp => (IEditHook)sp.GetRequiredService<TPlugin>());
        }

        if (providesComputedField)
        {
            _services.AddSingleton<IComputedFieldProvider>(sp => (IComputedFieldProvider)sp.GetRequiredService<TPlugin>());
        }

        if (providesBackgroundService)
        {
            _services.AddSingleton<IPluginBackgroundService>(sp => (IPluginBackgroundService)sp.GetRequiredService<TPlugin>());
        }

        if (providesCustomEndpoint)
        {
            _services.AddSingleton<ICustomEndpoint>(sp => (ICustomEndpoint)sp.GetRequiredService<TPlugin>());
        }

        if (providesOutputFormat)
        {
            _services.AddSingleton<IFeatureOutputFormat>(sp => (IFeatureOutputFormat)sp.GetRequiredService<TPlugin>());
        }

        if (providesDataStore)
        {
            // Gate plugin-contributed data providers dynamically behind Plugins:Enabled, the
            // Enterprise plugin.sdk entitlement, and reserved built-in provider name protection so
            // disabled or unlicensed plugins are never instantiated and runtime expiry takes effect
            // immediately without shadowing built-in providers.
            _services.AddSingleton<IFeatureDataProvider>(sp => new LicenseGatedFeatureDataProvider<TPlugin>(sp));
        }

        _registrations.Add(new PluginRegistration(
            manifest,
            type,
            providesValidator,
            providesFieldValidator,
            providesEditHook,
            providesComputedField,
            providesBackgroundService,
            providesCustomEndpoint,
            providesOutputFormat,
            providesDataStore));

        return this;
    }

    private static void EnforceCapabilities(
        PluginManifest manifest,
        bool providesBackgroundService,
        bool providesCustomEndpoint,
        bool providesOutputFormat,
        bool providesDataStore)
    {
        if (providesBackgroundService
            && !manifest.Capabilities.HasFlag(PluginCapability.BackgroundExecution))
        {
            throw new InvalidOperationException(
                $"Plugin '{manifest.Id}' implements IPluginBackgroundService but does not declare the "
                + "BackgroundExecution capability. Add Capabilities = PluginCapability.BackgroundExecution "
                + "to its [Plugin] attribute.");
        }

        if (providesCustomEndpoint
            && !manifest.Capabilities.HasFlag(PluginCapability.CustomEndpoints))
        {
            throw new InvalidOperationException(
                $"Plugin '{manifest.Id}' implements ICustomEndpoint but does not declare the "
                + "CustomEndpoints capability. Add Capabilities = PluginCapability.CustomEndpoints "
                + "to its [Plugin] attribute.");
        }

        if (providesOutputFormat
            && !manifest.Capabilities.HasFlag(PluginCapability.OutputFormats))
        {
            throw new InvalidOperationException(
                $"Plugin '{manifest.Id}' implements IFeatureOutputFormat but does not declare the "
                + "OutputFormats capability. Add Capabilities = PluginCapability.OutputFormats "
                + "to its [Plugin] attribute.");
        }

        if (providesDataStore
            && !manifest.Capabilities.HasFlag(PluginCapability.DataStore))
        {
            throw new InvalidOperationException(
                $"Plugin '{manifest.Id}' implements IFeatureDataProvider but does not declare the "
                + "DataStore capability. Add Capabilities = PluginCapability.DataStore "
                + "to its [Plugin] attribute.");
        }
    }

    private static readonly HashSet<string> ReservedBuiltInProviderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        DataProviderNames.Postgis,
        DataProviderNames.PostgreSql,
        "postgres",
        DataProviderNames.SqlServer,
        "mssql",
        DataProviderNames.MySql,
        DataProviderNames.DuckDb,
        DataProviderNames.GeoServicesRest,
        DataProviderNames.Oracle,
        DataProviderNames.Redshift,
        DataProviderNames.Snowflake,
        DataProviderNames.Databricks,
    };

    private static bool IsReservedBuiltInProviderName(string? providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            return true;
        }

        var trimmed = providerName.Trim();
        var normalized = DataProviderNames.Normalize(trimmed);
        return ReservedBuiltInProviderNames.Contains(trimmed)
            || ReservedBuiltInProviderNames.Contains(normalized);
    }

    private sealed class LicenseGatedFeatureDataProvider<TPlugin>(IServiceProvider services) : IFeatureDataProvider
        where TPlugin : class
    {
        private static readonly FeatureProviderCapabilities DisabledCapabilities = new()
        {
            SupportsReadPolicyEnforcement = true,
        };

        private readonly string _disabledProviderName = $"__honua_disabled_plugin_provider__{Guid.NewGuid():N}";
        private readonly object _resolveLock = new();
        private IFeatureDataProvider? _resolved;
        private bool _blockedReservedName;

        public string ProviderName => ResolveActiveProvider()?.ProviderName ?? _disabledProviderName;

        public FeatureProviderCapabilities Capabilities => ResolveActiveProvider()?.Capabilities ?? DisabledCapabilities;

        public IFeatureReader Reader => ResolveActiveProvider()?.Reader
            ?? throw new InvalidOperationException("Plugin data provider is disabled or unlicensed.");

        public IFeatureWriter? Writer => ResolveActiveProvider()?.Writer;

        private IFeatureDataProvider? ResolveActiveProvider()
        {
            if (_blockedReservedName || !IsPluginDataProviderEntitled())
            {
                return null;
            }

            if (_resolved is { } cached)
            {
                return cached;
            }

            lock (_resolveLock)
            {
                if (_blockedReservedName)
                {
                    return null;
                }

                if (_resolved is { } existing)
                {
                    return existing;
                }

                var candidate = (IFeatureDataProvider)services.GetRequiredService<TPlugin>();
                if (IsReservedBuiltInProviderName(candidate.ProviderName))
                {
                    _blockedReservedName = true;
                    return null;
                }

                _resolved = candidate;
                return candidate;
            }
        }

        private bool IsPluginDataProviderEntitled()
        {
            var options = services.GetService<IOptionsMonitor<PluginOptions>>()?.CurrentValue
                ?? services.GetService<IOptions<PluginOptions>>()?.Value;
            if (options is { Enabled: false })
            {
                return false;
            }

            var licensing = services.GetService<ILicenseEntitlementService>();
            return licensing is not null && licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive;
        }
    }
}
