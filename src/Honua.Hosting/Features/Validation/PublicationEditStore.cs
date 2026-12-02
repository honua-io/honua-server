// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Validation;

internal sealed record PublicationEditStore(IFeatureReader Reader, IFeatureWriter Writer)
{
    internal static IResult Refusal(HttpContext context) =>
        StandardErrorHelpers.CreateFromException(context, new ReadOnlyFeatureWriteException(ManagedWriteStorage.WriteRefusal));

    // Call after publication and operation authorization. Resolve both halves of the edit
    // against the same binding so precondition checks and writes see the same rows.
    internal static async Task<PublicationEditStore?> ResolveSourceAsync(
        HttpContext context, MetadataV2GraphSnapshot snapshot, MetadataV2Service? service,
        MetadataV2Object resource, MetadataV2Layer publication, int layerId, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<FeatureProviderQueryRouter>() is not { } router || service is null)
        {
            return null;
        }

        var binding = await router.ResolveBindingAsync(snapshot, service, resource, publication, layerId,
            FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        return binding.Provider is IBindableFeatureDataProvider provider &&
               provider.CreateWriterForBinding(binding) is { } writer
            ? new PublicationEditStore(provider.CreateReaderForBinding(binding), writer)
            : null;
    }
}
