// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// A replica records the service as its creator addressed it, by id or by name in any case.
// One service's name can be another's id, so the recorded text is resolved like a request path.
internal readonly record struct ServiceReplicas(IResourceValidator Services, MetadataV2Service Service)
{
    // Services of several protocols can share a name; replicas belong to the FeatureServer one while it is enabled.
    public static async Task<ResourceValidationResult<MetadataV2Service>> ResolveServiceAsync(
        IResourceValidator services, string address, CancellationToken cancellationToken)
    {
        var featureServer = await services
            .ValidateServiceV2Async(address, MetadataV2ServiceProtocols.FeatureServer, cancellationToken)
            .ConfigureAwait(false);
        return featureServer.IsValid
            ? featureServer
            : await services.ValidateServiceV2Async(address, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IncludeAsync(string recordedService, CancellationToken cancellationToken)
    {
        var recorded = await ResolveServiceAsync(Services, recordedService, cancellationToken).ConfigureAwait(false);
        return string.Equals(recorded.Resource?.Metadata.Id, Service.Metadata.Id, StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<TReplica>> ListAsync<TReplica>(
        Func<string, Task<IReadOnlyList<TReplica>>> listByAddress,
        Func<TReplica, string> recordedServiceOf,
        CancellationToken cancellationToken)
    {
        var listed = new List<TReplica>();
        foreach (var address in new[] { Service.Metadata.Id, Service.Metadata.Name }
            .Where(static address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            listed.AddRange(await listByAddress(address).ConfigureAwait(false));
        }

        var replicas = new List<TReplica>();
        foreach (var recorded in listed.GroupBy(recordedServiceOf))
        {
            if (await IncludeAsync(recorded.Key, cancellationToken).ConfigureAwait(false))
            {
                replicas.AddRange(recorded);
            }
        }

        return replicas;
    }
}
