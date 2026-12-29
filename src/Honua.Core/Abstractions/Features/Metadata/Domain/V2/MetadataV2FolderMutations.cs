// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2FolderMutations
{
    public static MetadataV2Graph Create(MetadataV2Graph graph, MetadataV2Folder folder)
    {
        ValidateName(folder.Metadata.Name);
        return MetadataV2PathReservations.Reconcile(graph, graph with { Folders = [.. graph.Folders, folder] });
    }

    public static MetadataV2Graph Update(MetadataV2Graph graph, MetadataV2Folder folder)
    {
        ValidateName(folder.Metadata.Name);
        var existing = graph.Folders.FirstOrDefault(f => f.Metadata.Id == folder.Metadata.Id);
        if (existing is { Deleted: true })
        {
            throw new MetadataV2FolderConflictException($"Folder '{existing.Metadata.Name}' is deleted and cannot be updated.");
        }

        var candidate = graph with
        {
            Folders = graph.Folders.Select(f => f.Metadata.Id == folder.Metadata.Id ? folder : f).ToArray()
        };
        return MetadataV2PathReservations.Reconcile(graph, candidate);
    }

    public static MetadataV2Graph Delete(MetadataV2Graph graph, string folderId)
    {
        RequireEmpty(graph, folderId);
        var candidate = graph with
        {
            Folders = graph.Folders.Select(f => f.Metadata.Id == folderId ? f with { Deleted = true } : f).ToArray()
        };
        return MetadataV2PathReservations.Reconcile(graph, candidate);
    }

    // Names the folder and how many services it holds, not which: the caller may not be allowed to see them.
    private static void RequireEmpty(MetadataV2Graph graph, string folderId)
    {
        var held = graph.Services.Where(s => s.FolderId == folderId).Select(s => s.Metadata.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (held == 0) return;
        var folderName = graph.Folders.FirstOrDefault(f => f.Metadata.Id == folderId)?.Metadata.Name ?? folderId;
        throw new MetadataV2FolderConflictException(
            $"Folder '{folderName}' still holds {held} {(held == 1 ? "service" : "services")}. Move them out of the folder, then delete it.");
    }

    private static void ValidateName(string name)
    {
        if (!MetadataV2ServicePaths.IsFolderName(name))
            throw new ArgumentException("Folder name must be an unreserved ASCII identifier beginning with a letter.");
    }

    public static MetadataV2Graph Move(MetadataV2Graph graph, string serviceName, string? folderId)
    {
        var candidate = graph with
        {
            Services = graph.Services.Select(s => string.Equals(s.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)
                ? s with { FolderId = folderId } : s).ToArray()
        };
        return MetadataV2PathReservations.Reconcile(graph, candidate);
    }

    public static MetadataV2Graph AssignFolders(MetadataV2Graph graph, IReadOnlyList<MetadataV2FolderAssignment> assignments)
    {
        var byService = assignments.ToDictionary(assignment => assignment.ServiceId, assignment => assignment.FolderId, StringComparer.Ordinal);
        var candidate = graph with
        {
            Services = graph.Services.Select(service => byService.TryGetValue(service.Metadata.Id, out var folderId)
                ? service with { FolderId = folderId } : service).ToArray()
        };
        return MetadataV2PathReservations.Reconcile(graph, candidate);
    }
}

public readonly record struct MetadataV2FolderAssignment(string ServiceId, string? FolderId);
