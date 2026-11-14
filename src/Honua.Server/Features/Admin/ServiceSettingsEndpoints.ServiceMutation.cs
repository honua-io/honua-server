// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal static partial class ServiceSettingsEndpoints
{
    // The Metadata v2 graph store uses optimistic concurrency: SaveAsync rejects a stale expected-etag with an
    // "etag mismatch" InvalidOperationException. Background writers (catalog cache, CRS warmup) can bump the
    // etag between our read and write, so the read-modify-write is retried a few times before surfacing.
    private const int MetadataMutationMaxAttempts = 5;

    private static bool IsEtagMismatch(Exception exception) =>
        exception is MetadataV2GraphConcurrencyException
        || exception is InvalidOperationException
        && exception.Message.Contains("etag mismatch", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the canonical Metadata v2 graph, applies <paramref name="mutate"/> to every
    /// service whose <c>Metadata.Name</c> matches <paramref name="serviceName"/>
    /// (case-insensitively), and persists the result. Multiple service entries can share
    /// a name when the same logical service is exposed under different protocols (e.g.
    /// FeatureServer / MapServer / Stac all named "test"), and the v1 admin endpoint
    /// updated all of them in one row because protocol toggles lived on a single
    /// per-service settings record. Retries on optimistic-concurrency etag mismatch.
    /// </summary>
    private static async Task MutateServicesByNameAsync(
        IMetadataV2GraphStore graphStore,
        string serviceName,
        Func<MetadataV2Service, MetadataV2Service> mutate,
        CancellationToken cancellationToken,
        string? expectedMetadataEtag = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (expectedMetadataEtag is not null &&
                !string.Equals(expectedMetadataEtag, snapshot.Etag, StringComparison.Ordinal))
            {
                throw new MetadataV2GraphConcurrencyException("Access policy metadata changed.", expectedMetadataEtag, snapshot.Etag);
            }

            var updated = MutateServiceGraph(snapshot.Graph, serviceName, mutate);
            if (updated is null)
            {
                return;
            }

            try
            {
                _ = await graphStore.SaveAsync(updated, snapshot.Etag, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (expectedMetadataEtag is not null && IsEtagMismatch(ex))
            {
                throw new MetadataV2GraphConcurrencyException("Access policy metadata changed during save.", expectedMetadataEtag, null);
            }
            catch (Exception ex) when (IsEtagMismatch(ex) && attempt < MetadataMutationMaxAttempts)
            {
                // Concurrent etag bump — re-read and re-apply the mutation against the fresh snapshot.
            }
        }
    }

    private static MetadataV2Graph? MutateServiceGraph(
        MetadataV2Graph graph,
        string serviceName,
        Func<MetadataV2Service, MetadataV2Service> mutate)
    {
        var services = graph.Services.ToArray();
        var mutatedAny = false;
        for (var i = 0; i < services.Length; i++)
        {
            if (string.Equals(services[i].Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase))
            {
                services[i] = mutate(services[i]);
                mutatedAny = true;
            }
        }

        return mutatedAny ? graph with { Services = services, Revision = graph.Revision + 1 } : null;
    }

}
