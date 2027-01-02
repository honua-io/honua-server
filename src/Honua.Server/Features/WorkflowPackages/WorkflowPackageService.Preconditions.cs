// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.WorkflowPackages;

internal sealed partial class WorkflowPackageService
{
    public async Task<WorkflowPackage?> TryCreateIdempotentPackageAsync(
        SaveWorkflowPackageRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        EnsureSaveRequestIsValid(request);
        var packageId = Normalize(request.PackageId)
            ?? throw new ArgumentException("packageId is required for idempotent package creation.", nameof(request));
        EnsureNewPackageIdIsValid(packageId, existing: null);
        var now = clock.GetUtcNow();
        var actor = ResolveActor(principal);
        var package = new WorkflowPackage
        {
            PackageId = packageId,
            Name = request.Name.Trim(),
            Description = Normalize(request.Description),
            Namespace = Normalize(request.Namespace),
            Graph = request.Graph,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actor,
            UpdatedBy = actor,
            Metadata = NormalizeMetadata(request.Metadata)
        };
        var saved = await store.TryCreatePackageAsync(package, cancellationToken).ConfigureAwait(false);
        if (saved is not null)
        {
            WorkflowPackageLog.PackageSaved(logger, saved.PackageId, saved.Graph.Nodes.Count);
        }

        return saved;
    }

    internal sealed record PackageUpdateContext(ClaimsPrincipal Principal, DateTimeOffset ExpectedUpdatedAt);

    public async Task<WorkflowPackage?> TryUpdatePackageAsync(
        SaveWorkflowPackageRequest request,
        PackageUpdateContext context,
        CancellationToken cancellationToken)
    {
        EnsureSaveRequestIsValid(request);
        var packageId = Normalize(request.PackageId)
            ?? throw new ArgumentException("packageId is required when updating a workflow package.", nameof(request));
        var existing = await store.GetPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.UpdatedAt != context.ExpectedUpdatedAt)
        {
            return null;
        }

        var package = new WorkflowPackage
        {
            PackageId = packageId,
            Name = request.Name.Trim(),
            Description = Normalize(request.Description),
            Namespace = Normalize(request.Namespace),
            Graph = request.Graph,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = clock.GetUtcNow(),
            CreatedBy = existing.CreatedBy ?? ResolveActor(context.Principal),
            UpdatedBy = ResolveActor(context.Principal),
            LatestVersion = existing.LatestVersion,
            Metadata = PreserveIdempotencyHash(existing.Metadata, NormalizeMetadata(request.Metadata))
        };
        var saved = await store.TryUpdatePackageAsync(
            new WorkflowPackageUpdateRequest { Package = package, ExpectedUpdatedAt = context.ExpectedUpdatedAt },
            cancellationToken).ConfigureAwait(false);
        if (saved is not null)
        {
            WorkflowPackageLog.PackageSaved(logger, saved.PackageId, saved.Graph.Nodes.Count);
        }

        return saved;
    }

    private static Dictionary<string, string> PreserveIdempotencyHash(
        IReadOnlyDictionary<string, string>? existing,
        Dictionary<string, string> incoming)
    {
        incoming.Remove(WorkflowPackageEndpoints.IdempotencyHashMetadataKey);
        if (existing is not null
            && existing.TryGetValue(WorkflowPackageEndpoints.IdempotencyHashMetadataKey, out var originalHash))
        {
            incoming[WorkflowPackageEndpoints.IdempotencyHashMetadataKey] = originalHash;
        }

        return incoming;
    }
}
