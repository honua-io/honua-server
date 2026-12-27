// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.WorkflowPackages;

// This store does not survive a restart, and a schedule definition can keep firing after its publication is gone.
internal sealed class InMemoryWorkflowPackageStore : IWorkflowPackageStore
{
    private readonly ConcurrentDictionary<string, WorkflowPackage> _packages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<WorkflowPackageVersion>> _versions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WorkflowPublication> _publications = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<IReadOnlyList<WorkflowPackage>> ListPackagesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<WorkflowPackage> packages = _packages.Values
            .OrderBy(package => package.Name, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult(packages);
    }

    public Task<WorkflowPackage?> GetPackageAsync(string packageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        cancellationToken.ThrowIfCancellationRequested();
        _packages.TryGetValue(packageId, out var package);
        return Task.FromResult(package);
    }

    public Task<WorkflowPackage?> TryCreatePackageAsync(
        WorkflowPackage package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_packages.TryAdd(package.PackageId, package) ? package : null);
        }
    }

    public Task<WorkflowPackage> SavePackageAsync(
        WorkflowPackage package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var latest = _versions.TryGetValue(package.PackageId, out var versions) && versions.Count > 0
                ? versions.Max(version => version.Version)
                : package.LatestVersion;
            var stored = package with { LatestVersion = latest };
            _packages[package.PackageId] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<WorkflowPackage?> TryUpdatePackageAsync(
        WorkflowPackageUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Package);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_packages.TryGetValue(request.Package.PackageId, out var existing)
                || existing.UpdatedAt != request.ExpectedUpdatedAt)
            {
                return Task.FromResult<WorkflowPackage?>(null);
            }

            var latest = _versions.TryGetValue(request.Package.PackageId, out var versions) && versions.Count > 0
                ? versions.Max(version => version.Version)
                : request.Package.LatestVersion;
            var stored = request.Package with { LatestVersion = latest };
            _packages[request.Package.PackageId] = stored;
            return Task.FromResult<WorkflowPackage?>(stored);
        }
    }

    public Task<WorkflowPackageVersion> CreateVersionAsync(
        string packageId,
        string packageHash,
        WorkflowGraph validatedGraph,
        WorkflowPackageValidationResult validation,
        string? createdBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageHash);
        ArgumentNullException.ThrowIfNull(validatedGraph);
        ArgumentNullException.ThrowIfNull(validation);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_packages.TryGetValue(packageId, out var package))
            {
                throw new KeyNotFoundException($"Workflow package '{packageId}' was not found.");
            }

            var lockedHash = WorkflowPackageGraphHasher.Compute(package.Graph);
            var validatedHash = WorkflowPackageGraphHasher.Compute(validatedGraph);
            if (!string.Equals(lockedHash, packageHash, StringComparison.Ordinal) ||
                !string.Equals(validatedHash, packageHash, StringComparison.Ordinal))
            {
                throw new WorkflowPackageGraphConflictException(packageId);
            }

            var versions = _versions.GetOrAdd(packageId, _ => []);
            var nextVersion = versions.Count == 0 ? 1 : versions.Max(version => version.Version) + 1;
            var version = new WorkflowPackageVersion
            {
                PackageId = packageId,
                Version = nextVersion,
                SchemaVersion = string.IsNullOrWhiteSpace(validatedGraph.SchemaVersion)
                    ? "workflow-package.v1"
                    : validatedGraph.SchemaVersion,
                PackageHash = packageHash,
                Graph = validatedGraph,
                Validation = validation,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = createdBy
            };

            versions.Add(version);
            _packages[packageId] = package with
            {
                LatestVersion = nextVersion,
                UpdatedAt = package.UpdatedAt
            };

            return Task.FromResult(version);
        }
    }

    public Task<WorkflowPackageVersion?> GetVersionAsync(
        string packageId,
        int version,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        cancellationToken.ThrowIfCancellationRequested();

        WorkflowPackageVersion? result;
        lock (_gate)
        {
            result = _versions.TryGetValue(packageId, out var versions)
                ? versions.FirstOrDefault(item => item.Version == version)
                : null;
        }

        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<WorkflowPackageVersion>> ListVersionsAsync(
        string packageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<WorkflowPackageVersion> result;
        lock (_gate)
        {
            result = _versions.TryGetValue(packageId, out var versions)
                ? versions.OrderByDescending(version => version.Version).ToArray()
                : Array.Empty<WorkflowPackageVersion>();
        }

        return Task.FromResult(result);
    }

    public Task<WorkflowPublication> SavePublicationAsync(
        WorkflowPublication publication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        cancellationToken.ThrowIfCancellationRequested();

        // Publications are immutable, stable run targets. Reject re-use of an existing
        // publication id rather than overwriting it, so a second publish cannot silently
        // retarget a live publication to a different package/version.
        if (!_publications.TryAdd(publication.PublicationId, publication))
        {
            throw new WorkflowPublicationConflictException(publication.PublicationId);
        }

        return Task.FromResult(publication);
    }

    public Task<WorkflowPublication?> GetPublicationAsync(
        string publicationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        cancellationToken.ThrowIfCancellationRequested();
        _publications.TryGetValue(publicationId, out var publication);
        return Task.FromResult(publication);
    }

    public Task<IReadOnlyList<WorkflowPublication>> ListPublicationsAsync(
        string? packageId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<WorkflowPublication> result = _publications.Values
            .Where(publication => string.IsNullOrWhiteSpace(packageId)
                                  || string.Equals(publication.PackageId, packageId, StringComparison.Ordinal))
            .OrderByDescending(publication => publication.CreatedAt)
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<WorkflowPublication?> DeletePublicationAsync(
        string publicationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        cancellationToken.ThrowIfCancellationRequested();
        _publications.TryRemove(publicationId, out var publication);
        return Task.FromResult(publication);
    }

    public Task<bool> TryUndoSavePublicationAsync(
        WorkflowPublication saved,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saved);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            _publications.TryGetValue(saved.PublicationId, out var stored)
            && stored.CreatedAt == saved.CreatedAt
            && _publications.TryRemove(KeyValuePair.Create(saved.PublicationId, stored)));
    }

    public Task<WorkflowPublication?> SetPublicationStatusAsync(
        string publicationId,
        WorkflowPublicationStatus status,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_publications.TryGetValue(publicationId, out var existing))
            {
                return Task.FromResult<WorkflowPublication?>(null);
            }

            var updated = existing with { Status = status };
            _publications[publicationId] = updated;
            return Task.FromResult<WorkflowPublication?>(updated);
        }
    }

    public Task<bool> TryReplaceWorkflowDefinitionIdAsync(
        string publicationId,
        string expectedDefinitionId,
        string replacementDefinitionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDefinitionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(replacementDefinitionId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_publications.TryGetValue(publicationId, out var existing)
                || !string.Equals(existing.WorkflowDefinitionId, expectedDefinitionId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _publications[publicationId] = existing with { WorkflowDefinitionId = replacementDefinitionId };
            return Task.FromResult(true);
        }
    }
}
