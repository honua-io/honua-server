// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Core.Features.FeatureStore.Services;

public sealed partial class FeatureProviderQueryRouter
{
    // Defer binding until the renderer knows whether this layer will be drawn. Keep the
    // registration bound to the same publication and snapshot used to look up its style.
    public async ValueTask<StyledQuery?> TryPrepareStyledQueryAsync(
        MetadataV2ServiceLayerTriple layer,
        IRegisteredLayerStyleLookup lookup,
        CancellationToken cancellationToken)
    {
        if (layer.StorageLayerId is not { } id ||
            ResolveLayerRegistration(layer) is not { } target ||
            FeatureStorageMapping.IsServerManagedTable(layer.Resource, target.Binding))
        {
            return null;
        }

        var resolved = await lookup.TryGetRegisteredLayerStyleAsync(target.Registration, id, cancellationToken)
            .ConfigureAwait(false);
        return resolved is null ? null : new StyledQuery(this, layer, resolved);
    }

    public sealed class StyledQuery
    {
        private readonly FeatureProviderQueryRouter _router;
        private readonly MetadataV2ServiceLayerTriple _layer;
        private readonly RegisteredLayerStyle _resolved;

        internal StyledQuery(
            FeatureProviderQueryRouter router, MetadataV2ServiceLayerTriple layer, RegisteredLayerStyle resolved)
        {
            _router = router;
            _layer = layer;
            _resolved = resolved;
        }

        public LayerStyleDefinition? Style => _resolved.Style;

        public StyledQuery WithCallerResource(MetadataV2Object callerResource)
            => new(_router, _layer with { Resource = callerResource }, _resolved);

        public Task<FeatureProviderBinding> ResolveBindingAsync(CancellationToken cancellationToken)
            => _router.ResolveRegisteredBindingAsync(_layer, _resolved.Connection, cancellationToken);

        public async Task<IFeatureReader> ResolveReaderAsync(CancellationToken cancellationToken)
            => CreateReader(await ResolveBindingAsync(cancellationToken).ConfigureAwait(false));
    }
}
