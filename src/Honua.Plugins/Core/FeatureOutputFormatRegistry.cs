// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Reflection;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Plugins;

internal sealed class FeatureOutputFormatRegistry : IFeatureOutputFormatRegistry
{
    // Wire tokens owned by the built-in export writers; a plugin may not shadow these.
    private static readonly FrozenSet<string> ReservedFormatIds =
        new[] { "csv", "shapefile", "gpkg", "geojson", "json", "pbf" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly IServiceProvider? _services;
    private readonly IOptionsMonitor<PluginOptions>? _optionsMonitor;
    private readonly object _loadLock = new();
    private FrozenDictionary<string, IFeatureOutputFormat>? _formats;
    private PluginOutputFormatDescriptor[]? _advertised;
    private readonly ILicenseEntitlementService _licensing;
    private readonly bool _enabledByConfig;

    internal FeatureOutputFormatRegistry(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _optionsMonitor = services.GetService<IOptionsMonitor<PluginOptions>>();
        _licensing = services.GetRequiredService<ILicenseEntitlementService>();
        _enabledByConfig = (_optionsMonitor?.CurrentValue
            ?? services.GetService<IOptions<PluginOptions>>()?.Value)?.Enabled ?? true;
        if (IsEnabledAndLicensed)
        {
            EnsureLoaded();
        }
    }

    public FeatureOutputFormatRegistry(
        IEnumerable<IFeatureOutputFormat> formats,
        ILicenseEntitlementService licensing,
        IOptions<PluginOptions> options)
    {
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(options);
        _licensing = licensing ?? throw new ArgumentNullException(nameof(licensing));
        _enabledByConfig = options.Value.Enabled;
        (_formats, _advertised) = BuildIndex(formats);
    }

    public bool HasFormats => IsEnabledAndLicensed && EnsureLoaded().Formats.Count > 0;

    public IReadOnlyCollection<PluginOutputFormatDescriptor> AdvertisedFormats
        => IsEnabledAndLicensed ? EnsureLoaded().Advertised : [];

    public bool TryGetFormat(string formatId, out IFeatureOutputFormat? format)
    {
        format = null;
        if (string.IsNullOrWhiteSpace(formatId) || !IsEnabledAndLicensed)
        {
            return false;
        }

        return EnsureLoaded().Formats.TryGetValue(formatId, out format);
    }

    private bool IsEnabledAndLicensed
        => (_optionsMonitor?.CurrentValue.Enabled ?? _enabledByConfig)
           && _licensing.CheckEntitlement(FeatureCatalog.PluginSdkKey).IsActive;

    private (FrozenDictionary<string, IFeatureOutputFormat> Formats, PluginOutputFormatDescriptor[] Advertised) EnsureLoaded()
    {
        if (_formats is { } formats && _advertised is { } advertised)
        {
            return (formats, advertised);
        }

        lock (_loadLock)
        {
            if (_formats is null || _advertised is null)
            {
                (_formats, _advertised) = BuildIndex(_services!.GetServices<IFeatureOutputFormat>());
            }

            return (_formats, _advertised);
        }
    }

    private static (FrozenDictionary<string, IFeatureOutputFormat> Formats, PluginOutputFormatDescriptor[] Advertised) BuildIndex(
        IEnumerable<IFeatureOutputFormat> formats)
    {
        var map = new Dictionary<string, IFeatureOutputFormat>(StringComparer.OrdinalIgnoreCase);
        foreach (var format in formats)
        {
            var id = format.FormatId;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidOperationException(
                    $"Plugin output format '{format.GetType().FullName}' declares an empty FormatId.");
            }

            if (ReservedFormatIds.Contains(id))
            {
                throw new InvalidOperationException(
                    $"Plugin output format '{PluginIdOf(format)}' uses the reserved format id '{id}'. "
                    + "Choose a distinct token that does not collide with a built-in format.");
            }

            if (!map.TryAdd(id, format))
            {
                throw new InvalidOperationException(
                    $"Two plugin output formats declare the same format id '{id}'. Format ids must be unique.");
            }
        }

        var frozen = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var descriptors = frozen.Values
            .Select(f => new PluginOutputFormatDescriptor(f.FormatId, f.MediaType, f.FileExtension, PluginIdOf(f)))
            .ToArray();
        return (frozen, descriptors);
    }

    private static string PluginIdOf(object instance)
    {
        var type = instance.GetType();
        return type.GetCustomAttribute<PluginAttribute>()?.Id ?? type.FullName ?? type.Name;
    }
}
