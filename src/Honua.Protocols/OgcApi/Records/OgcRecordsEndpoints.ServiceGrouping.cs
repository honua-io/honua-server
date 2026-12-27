// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.Ogc.Api.Records;

internal static partial class OgcRecordsEndpoints
{
    private readonly record struct ServiceRecordScope(MetadataV2GraphSnapshot Snapshot, string BaseUrl);

    private readonly record struct ServiceGroupKey(string? Tenant, string? Folder, string Name);

    private sealed class ServiceGroupKeyComparer : IEqualityComparer<ServiceGroupKey>
    {
        public static readonly ServiceGroupKeyComparer Instance = new();

        public bool Equals(ServiceGroupKey x, ServiceGroupKey y)
            => string.Equals(x.Tenant, y.Tenant, StringComparison.Ordinal)
                && string.Equals(x.Folder, y.Folder, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ServiceGroupKey obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Tenant, StringComparer.Ordinal);
            hash.Add(obj.Folder, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.Name, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }

    private sealed record VisibleServiceGroup(
        ServiceGroupKey Key,
        MetadataV2Service Service,
        (MetadataV2Layer Publication, MetadataV2Object? Resource)[] VisiblePublications)
    {
        public MetadataV2TimeRange? Time { get; init; }
        public ImmutableArray<double>? Bbox { get; init; }
    }

    private static IEnumerable<IGrouping<ServiceGroupKey, MetadataV2Service>> GroupServicesByScope(MetadataV2Graph graph)
        => graph.Services
            .GroupBy(
                service => new ServiceGroupKey(
                    MetadataV2ServicePaths.NormalizeTenant(service.Metadata.Tenant),
                    ResolveFolderName(graph, service),
                    service.Metadata.Name),
                ServiceGroupKeyComparer.Instance)
            .OrderBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key.Folder ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key.Tenant ?? string.Empty, StringComparer.Ordinal);

    private static string? ResolveFolderName(MetadataV2Graph graph, MetadataV2Service service)
        => service.FolderId is null
            ? null
            : graph.Folders.FirstOrDefault(folder => string.Equals(folder.Metadata.Id, service.FolderId, StringComparison.Ordinal))?.Metadata.Name;

    private static string ResolveServiceRecordId(ServiceGroupKey key, IReadOnlyList<VisibleServiceGroup> groups)
    {
        var sameNameCount = groups.Count(candidate =>
            string.Equals(candidate.Key.Name, key.Name, StringComparison.OrdinalIgnoreCase));
        if (sameNameCount <= 1)
        {
            return $"service:{key.Name}";
        }

        var qualifiedName = string.IsNullOrEmpty(key.Folder) ? key.Name : $"{key.Folder}/{key.Name}";
        var sameQualifiedCount = groups.Count(candidate =>
            string.Equals(candidate.Key.Folder, key.Folder, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Key.Name, key.Name, StringComparison.OrdinalIgnoreCase));
        if (sameQualifiedCount <= 1 || key.Tenant is null)
        {
            return $"service:{qualifiedName}";
        }

        return $"service:{key.Tenant}:{qualifiedName}";
    }

    private static void AppendServiceRecords(
        List<CatalogRecord> records,
        IReadOnlyList<VisibleServiceGroup> serviceGroups,
        ServiceRecordScope scope)
    {
        foreach (var serviceGroup in serviceGroups)
        {
            var recordId = ResolveServiceRecordId(serviceGroup.Key, serviceGroups);
            records.Add(CreateServiceRecord(serviceGroup, recordId, scope));
        }
    }
}
