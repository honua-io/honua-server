// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService : ILayerPublicationScopeReader
{
    // Same source as the publication check.
    public async Task<string> ReadPublicationScopeAsync(
        LayerPublicationTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var graph = await LoadPublicationGraphAsync(sharedMetadataTransaction: null, cancellationToken).ConfigureAwait(false);
        return LayerPublicationScope.Fingerprint(graph, PublicationTargetOf(target.ServiceName, target.FolderId));
    }

    // The persisted graph, or the bootstrap snapshot a first publication saves against.
    private async Task<MetadataV2Graph> LoadPublicationGraphAsync(
        NpgsqlTransaction? sharedMetadataTransaction, CancellationToken cancellationToken)
    {
        var (graph, etag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken).ConfigureAwait(false);
        return etag is null
            ? (await _metadataGraphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false)).Graph
            : graph;
    }

    private static LayerPublicationTarget PublicationTargetOf(string? serviceName, string? folderId)
        => new(NormalizeServiceName(serviceName), folderId);
}
