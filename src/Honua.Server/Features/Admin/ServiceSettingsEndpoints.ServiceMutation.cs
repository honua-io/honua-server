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
        Func<MetadataV2Graph, MetadataV2Service, MetadataV2Service> Apply,
        Func<MetadataV2Service, bool> IsVisible)
    {
        public Func<MetadataV2GraphSnapshot, MetadataV2GraphSnapshot, string?>? Validate { get; init; }
    }

    // Services of one name are saved together. One that publishes only rasters is not given protocols that serve only features.
    private static string[] ProtocolsFor(MetadataV2Graph graph, MetadataV2Service service, string[] requested)
        => PublishesOnlyRasters(graph, service)
            ? [.. requested.Except(ServiceProtocols.ServingOnlyFeatures.Except(service.Protocols, StringComparer.Ordinal), StringComparer.Ordinal)]
            : requested;

    private static string? DescribeWithheldProtocols(IReadOnlyList<MetadataV2Service> services, string[] requested)
    {
        var withheld = services
            .Select(service => (service.Metadata.Id, Protocols: requested.Except(service.Protocols, StringComparer.Ordinal).ToArray()))
            .Where(static service => service.Protocols.Length > 0)
            .Select(static service => $"Service '{service.Id}' publishes only rasters, so these were not enabled for it: {string.Join(", ", service.Protocols)}.")
            .ToArray();
        return withheld.Length == 0 ? null : string.Join(" ", withheld);
    }

    private static bool PublishesOnlyRasters(MetadataV2Graph graph, MetadataV2Service service)
    {
        var published = graph.Publications
            .Where(publication => string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal))
            .Select(static publication => publication.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        return published.Count > 0
            && graph.Resources
                .Where(resource => published.Contains(resource.Metadata.Id))
                .All(static resource => resource.Type == MetadataV2ObjectType.RasterDataset);
    }

    private static string? DescribeUnservableProtocols(IReadOnlyCollection<MetadataV2Service> services)
        => services.All(static service => service.Protocols.Count == 0)
            ? "This service publishes only rasters, and the requested protocols serve only features. Enable at least one of: "
                + $"{string.Join(", ", ServiceProtocols.LayerServices.Except(ServiceProtocols.ServingOnlyFeatures, StringComparer.Ordinal))}."
            : null;

    private static string? DescribeProtocolClash(
        MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate, IEnumerable<MetadataV2Service> services)
#if HONUA_EXCLUDE_GEOSERVICES
        => null;
#else
        => ServiceRelationshipIdRule.DescribeIntroducedProtocolClash(
            current, candidate, services.Select(static service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal));
#endif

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
        Func<MetadataV2Graph, MetadataV2Service, MetadataV2Service> mutate,
        Func<MetadataV2Service, bool> isVisible)
    {
        var services = graph.Services.ToArray();
        var mutatedAny = false;
        for (var i = 0; i < services.Length; i++)
        {
            if (string.Equals(services[i].Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase) &&
                isVisible(services[i]))
            {
                services[i] = mutate(graph, services[i]);
                mutatedAny = true;
            }
        }

        return mutatedAny ? graph with { Services = services, Revision = graph.Revision + 1 } : null;
    }
}
