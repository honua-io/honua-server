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

    private sealed record ServiceMutation(
        IMetadataV2GraphStore Store,
        string ServiceName,
        Func<MetadataV2Service, MetadataV2Service> Apply,
        Func<MetadataV2Service, bool> IsVisible)
    {
        public Func<MetadataV2GraphSnapshot, MetadataV2GraphSnapshot, string?>? Validate { get; init; }
    }

    private sealed class ServiceMutationValidationException(string message) : Exception(message);

    // Update every visible protocol entry sharing a service name; unpinned writes retry concurrency conflicts.
    private static async Task<bool> MutateServicesByNameAsync(
        ServiceMutation mutation,
        CancellationToken cancellationToken,
        string? expectedMetadataEtag = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await mutation.Store.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var updated = MutateServiceGraph(snapshot.Graph, mutation.ServiceName, mutation.Apply, mutation.IsVisible);
            if (updated is null)
            {
                return false;
            }

            if (expectedMetadataEtag is not null &&
                !string.Equals(expectedMetadataEtag, snapshot.Etag, StringComparison.Ordinal))
            {
                throw new MetadataV2GraphConcurrencyException("Access policy metadata changed.", expectedMetadataEtag, snapshot.Etag);
            }

            if (mutation.Validate?.Invoke(snapshot, new MetadataV2GraphSnapshot(updated, snapshot.Etag, snapshot.LoadedAt)) is { } error)
            {
                throw new ServiceMutationValidationException(error);
            }

            try
            {
                _ = await mutation.Store.SaveAsync(updated, snapshot.Etag, cancellationToken).ConfigureAwait(false);
                return true;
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
        Func<MetadataV2Service, MetadataV2Service> mutate,
        Func<MetadataV2Service, bool> isVisible)
    {
        var services = graph.Services.ToArray();
        var mutatedAny = false;
        for (var i = 0; i < services.Length; i++)
        {
            if (string.Equals(services[i].Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase) &&
                isVisible(services[i]))
            {
                services[i] = mutate(services[i]);
                mutatedAny = true;
            }
        }

        return mutatedAny ? graph with { Services = services, Revision = graph.Revision + 1 } : null;
    }
}
