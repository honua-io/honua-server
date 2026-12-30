// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Features.Geoprocessing;

// Seeds the default GP service only on an uninitialized empty metadata graph.
internal sealed partial class GeoprocessingServiceSeeder(
    IMetadataV2GraphStore graphStore,
    ILogger<GeoprocessingServiceSeeder> logger)
{
    internal const string ServiceId = "svc-geoprocessing";

    internal const string ServiceName = "geoprocessing";

    public async Task EnsureSeededAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var baseGraph = snapshot.Graph;
        var expectedEtag = snapshot.Etag;

        if (!IsUninitializedEmptyGraph(baseGraph))
        {
            Log.AlreadyInitialized(logger, baseGraph.Revision, baseGraph.Services.Count);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var gpService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = ServiceId,
                Name = ServiceName,
                Description =
                    "Default geoprocessing service exposing the built-in GP task catalog "
                    + "through the GeoServices GPServer facade (honua-server#2349)."
            },
            ServiceType = MetadataV2ServiceType.Custom,
            Route = $"/rest/services/{ServiceName}/GPServer",
            Protocols = [MetadataV2ServiceProtocols.GPServer, MetadataV2ServiceProtocols.OgcApiProcesses],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            // Discovery/submit on the GP facade is anonymous by design (execution is
            // still authorized by the shared process-execute grant), matching the
            // AllowAnonymous GPServer endpoints.
            AccessPolicy = new AccessPolicy { AllowAnonymous = true }
        };

        var updatedGraph = baseGraph with
        {
            Revision = Math.Max(baseGraph.Revision + 1, 1),
            GeneratedAt = now,
            Services = [gpService]
        };

        await TrySaveSeededGraphAsync(updatedGraph, expectedEtag, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsUninitializedEmptyGraph(MetadataV2Graph graph)
        => graph.Revision == 0
           && graph.Services.Count == 0
           && graph.Resources.Count == 0
           && graph.Publications.Count == 0
           && graph.Connections.Count == 0
           && graph.StorageBindings.Count == 0
           && graph.Catalogs.Count == 0
           && graph.Folders.Count == 0
           && graph.ServicePathAliases.Count == 0
           && graph.ProjectionProfiles.Count == 0
           && graph.Policies.Count == 0
           && graph.Roles.Count == 0
           && graph.ExtensionPoints.Count == 0;

    private async Task TrySaveSeededGraphAsync(
        MetadataV2Graph updatedGraph,
        string? expectedEtag,
        CancellationToken cancellationToken)
    {
        try
        {
            await graphStore.SaveAsync(updatedGraph, expectedEtag, cancellationToken).ConfigureAwait(false);
            Log.Seeded(logger, ServiceName);
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            // Another writer (such as SQL seeding or an admin publish) updated the
            // graph between our read and write; never overwrite its snapshot.
            Log.SeedSkippedConcurrentWrite(logger, ServiceName);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(9730, LogLevel.Information,
            "Default geoprocessing GPServer service seeded as '{ServiceName}'")]
        public static partial void Seeded(ILogger logger, string serviceName);

        [LoggerMessage(9731, LogLevel.Debug,
            "Metadata graph already initialized (revision {Revision}, {ServiceCount} services); default GP service seed skipped")]
        public static partial void AlreadyInitialized(ILogger logger, long revision, int serviceCount);

        [LoggerMessage(9733, LogLevel.Information,
            "Default geoprocessing GPServer service '{ServiceName}' seed skipped after concurrent metadata update")]
        public static partial void SeedSkippedConcurrentWrite(ILogger logger, string serviceName);
    }
}
