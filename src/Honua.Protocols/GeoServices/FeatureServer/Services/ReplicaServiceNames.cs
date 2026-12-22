// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// A replica records the service as its creator addressed it, by id or by name in any case.
internal static class ReplicaServiceNames
{
    public static bool Identify(MetadataV2Service service, string recordedService)
        => Of(service).Contains(recordedService, StringComparer.OrdinalIgnoreCase);

    public static async Task<IReadOnlyList<TReplica>> ListAsync<TReplica>(
        MetadataV2Service service, Func<string, Task<IReadOnlyList<TReplica>>> listByRecordedService)
    {
        var replicas = new List<TReplica>();
        foreach (var name in Of(service))
        {
            replicas.AddRange(await listByRecordedService(name).ConfigureAwait(false));
        }

        return replicas;
    }

    private static IEnumerable<string> Of(MetadataV2Service service)
        => new[] { service.Metadata.Id, service.Metadata.Name }
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase);
}
