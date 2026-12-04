// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Io.Export;

// An export writes the rows the query protocols serve. A layer outside the server's own features table
// (a customer's table on a data connection, another provider) is read through its bound reader, so it
// exports that table as it is now rather than the copy taken at publish.
internal static class ExportLayerReader
{
    public const string UnsupportedProviderMessage =
        "This layer's data provider cannot stream an export. Query the layer through FeatureServer or OGC API Features instead.";

    public static async Task<IFeatureReader?> ResolveSourceReaderAsync(
        IServiceProvider services,
        MetadataV2ServiceLayerTriple layer,
        CancellationToken cancellationToken)
    {
        var router = services.GetService<FeatureProviderQueryRouter>();
        return router is null
            ? null
            : await router.ResolveSourceReaderAsync(layer, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
    }

    // Storage layer ids are allocated per connection, so a queued job also pins the binding it was planned against.
    public static string? ResolveStorageBindingId(MetadataV2ServiceLayerTriple layer)
        => layer.Snapshot?.ResolveStorageBinding(layer.Publication)?.Metadata.Id;

    public static async Task<IStreamingFeatureStore> ResolveJobStreamAsync(
        IServiceProvider services,
        ExportJob job,
        CancellationToken cancellationToken)
    {
        var validator = services.GetService<IResourceValidator>();
        if (validator is null)
        {
            return services.GetRequiredService<IStreamingFeatureStore>();
        }

        var validation = await validator.ValidateServiceLayerV2Async(job.ServiceName, job.ServiceLayerIndex, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid
            || validation.Resource.StorageLayerId != job.StorageLayerId
            || !string.Equals(ResolveStorageBindingId(validation.Resource), job.StorageBindingId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The exported layer is no longer published with the same storage.");
        }

        return await ResolveSourceReaderAsync(services, validation.Resource, cancellationToken).ConfigureAwait(false) switch
        {
            null => services.GetRequiredService<IStreamingFeatureStore>(),
            IStreamingFeatureStore stream => stream,
            _ => throw new InvalidOperationException(UnsupportedProviderMessage)
        };
    }
}
