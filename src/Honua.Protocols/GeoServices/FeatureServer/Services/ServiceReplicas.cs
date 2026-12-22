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
    public async Task<bool> IncludeAsync(string recordedService, CancellationToken cancellationToken)
    {
        var recorded = await Services
            .ValidateServiceV2Async(recordedService, MetadataV2ServiceProtocols.FeatureServer, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(recorded.Resource?.Metadata.Id, Service.Metadata.Id, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<TReplica>> ListAsync<TReplica>(
        Func<string, Task<IReadOnlyList<TReplica>>> listByRecordedService, CancellationToken cancellationToken)
    {
        var replicas = new List<TReplica>();
        foreach (var address in new[] { Service.Metadata.Id, Service.Metadata.Name }
            .Where(static address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await IncludeAsync(address, cancellationToken).ConfigureAwait(false))
            {
                replicas.AddRange(await listByRecordedService(address).ConfigureAwait(false));
            }
        }

        return replicas;
    }
}
