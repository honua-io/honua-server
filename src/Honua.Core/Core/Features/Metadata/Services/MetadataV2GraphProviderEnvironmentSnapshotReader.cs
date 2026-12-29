// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

internal sealed class MetadataV2GraphProviderEnvironmentSnapshotReader(
    IMetadataV2GraphProvider graphProvider) : IMetadataV2EnvironmentSnapshotReader
{
    public async ValueTask<MetadataV2GraphSnapshot?> GetCurrentAsync(
        string environment,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return MatchesEnvironment(snapshot, environment) ? snapshot : null;
    }

    public async ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(
        string environment,
        long revision,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        var snapshot = await graphProvider.GetByRevisionAsync(revision, cancellationToken).ConfigureAwait(false);
        return snapshot is not null && MatchesEnvironment(snapshot, environment) ? snapshot : null;
    }

    public async ValueTask<MetadataV2GraphSnapshot?> GetByEtagAsync(
        string environment,
        string etag,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCurrentAsync(environment, cancellationToken).ConfigureAwait(false);
        return snapshot is not null && string.Equals(snapshot.Etag, etag, StringComparison.Ordinal) ? snapshot : null;
    }

    private static bool MatchesEnvironment(MetadataV2GraphSnapshot snapshot, string environment)
        => string.Equals(snapshot.Graph.Environment, environment.Trim(), StringComparison.OrdinalIgnoreCase);
}
