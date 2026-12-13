// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Services;

public sealed class FeatureDataProviderRegistry : IFeatureDataProviderRegistry
{
    private readonly Dictionary<string, IFeatureDataProvider> _providers;

    public FeatureDataProviderRegistry(IEnumerable<IFeatureDataProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        _providers = new Dictionary<string, IFeatureDataProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null || string.IsNullOrWhiteSpace(provider.ProviderName))
            {
                continue;
            }

            var providerName = DataProviderNames.Normalize(provider.ProviderName);
            RegisterProvider(providerName, provider);

            if (providerName.Equals(DataProviderNames.Postgis, StringComparison.OrdinalIgnoreCase))
            {
                RegisterProvider(DataProviderNames.PostgreSql, provider);
            }
            else if (providerName.Equals(DataProviderNames.PostgreSql, StringComparison.OrdinalIgnoreCase))
            {
                RegisterProvider(DataProviderNames.Postgis, provider);
            }
        }
    }

    private void RegisterProvider(string providerName, IFeatureDataProvider provider)
    {
        if (_providers.TryGetValue(providerName, out var existing))
        {
            if (ReferenceEquals(existing, provider))
            {
                return;
            }

            throw new InvalidOperationException(
                $"Feature data provider '{providerName}' is already registered and cannot be shadowed by '{provider.GetType().Name}'.");
        }

        _providers[providerName] = provider;
    }

    public IReadOnlyCollection<IFeatureDataProvider> Providers => _providers.Values;

    public bool TryGetProvider(string providerName, out IFeatureDataProvider provider)
        => _providers.TryGetValue(DataProviderNames.Normalize(providerName), out provider!);
}
