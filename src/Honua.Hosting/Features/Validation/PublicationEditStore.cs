// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Validation;

internal sealed record PublicationEditStore(IFeatureReader Reader, IFeatureWriter Writer)
{
    internal static IResult Refusal(HttpContext context) =>
        StandardErrorHelpers.CreateFromException(context, new ReadOnlyFeatureWriteException(ManagedWriteStorage.WriteRefusal));

}

internal sealed record PublicationEditTarget(MetadataV2GraphSnapshot Snapshot, MetadataV2Service? Service, MetadataV2Layer Publication)
{
    internal async Task<bool> HasSourceWriterAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (ManagedWriteStorage.SourceTableOf(Snapshot, Publication) is null)
        {
            return false;
        }
        try
        {
            return await ResolveSourceAsync(context, cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            return false;
        }
    }

    // Call after publication and operation authorization. Resolve both halves of the edit
    // against the same binding so precondition checks and writes see the same rows.
    internal async Task<PublicationEditStore?> ResolveSourceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Service is null || context.RequestServices.GetService<FeatureProviderQueryRouter>() is not { } router ||
            Snapshot.ResolveResource(Publication) is not { Type: not MetadataV2ObjectType.RasterDataset } resource ||
            Snapshot.ResolveStorageLayerId(Publication, resource) is not { } layerId)
        {
            return null;
        }
        var binding = await router.ResolveBindingAsync(Snapshot, Service, resource, Publication, layerId,
            FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        return binding.Provider is IBindableFeatureDataProvider provider &&
               provider.CreateWriterForBinding(binding) is { } writer
            ? new PublicationEditStore(
                provider.CreateReaderForBinding(binding),
                FeatureWriterDecoration.WrapExternalWriter(context.RequestServices, writer))
            : null;
    }
}
