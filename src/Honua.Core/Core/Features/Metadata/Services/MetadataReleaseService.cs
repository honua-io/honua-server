// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class MetadataReleaseService(
    IMetadataV2EnvironmentSnapshotReader snapshotReader,
    IMetadataReleasePackageStore packageStore,
    TimeProvider? timeProvider,
    ILogger<MetadataReleaseService> logger) : IMetadataReleaseService
{
    private const int MaxBindingEnvironments = 10;
    private const int MaxBindingSemanticIds = 500;
    private const int MaxPackageEntries = 1000;
    private const int DefaultListLimit = 50;
    private const int MaxListLimit = 500;
    private const string ContentVersionAnnotation = "honua.io/content-version-id";
    private const string ContentVersionCamelAnnotation = "contentVersionId";
    private const string ProvenanceAnnotation = "honua.io/provenance-ref";
    private static readonly ActivitySource ActivitySource = new("Honua.Core.Metadata");

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<MetadataSemanticInventoryResponse?> GetSemanticInventoryAsync(
        string environment,
        MetadataSemanticInventoryFilter filter,
        CancellationToken cancellationToken = default)
    {
        ValidateEnvironment(environment);
        using var activity = ActivitySource.StartActivity("honua.metadata.release.inventory", ActivityKind.Internal);
        activity?.SetTag("metadata.environment", environment);

        var snapshot = await snapshotReader.GetCurrentAsync(environment, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        var entries = ProjectInventory(snapshot, filter);
        activity?.SetTag("metadata.revision", snapshot.Revision);
        activity?.SetTag("metadata.inventory.count", entries.Count);
        MetadataReleaseServiceLog.InventoryProjected(logger, environment, snapshot.Revision, entries.Count);

        return new MetadataSemanticInventoryResponse
        {
            Environment = snapshot.Graph.Environment,
            Revision = snapshot.Revision,
            ETag = snapshot.Etag,
            GeneratedAt = _timeProvider.GetUtcNow(),
            Entries = entries,
        };
    }

    public async Task<MetadataEnvironmentBindingsResponse> GetEnvironmentBindingsAsync(
        MetadataEnvironmentBindingsRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var environments = NormalizeRequiredList(request.Environments, nameof(request.Environments), MaxBindingEnvironments);
        var semanticIds = NormalizeRequiredList(request.SemanticIds, nameof(request.SemanticIds), MaxBindingSemanticIds);

        using var activity = ActivitySource.StartActivity("honua.metadata.release.bindings", ActivityKind.Internal);
        activity?.SetTag("metadata.environment.count", environments.Count);
        activity?.SetTag("metadata.semantic_id.count", semanticIds.Count);

        var bindings = new List<MetadataEnvironmentBindingSummary>(environments.Count * semanticIds.Count);
        foreach (var environment in environments)
        {
            var snapshot = await snapshotReader.GetCurrentAsync(environment, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                foreach (var semanticId in semanticIds)
                {
                    bindings.Add(new MetadataEnvironmentBindingSummary
                    {
                        SemanticId = semanticId,
                        Environment = environment,
                        State = MetadataEnvironmentBindingState.EnvironmentUnavailable,
                    });
                }
                continue;
            }

            foreach (var semanticId in semanticIds)
            {
                bindings.Add(ProjectBinding(snapshot, semanticId));
            }
        }

        MetadataReleaseServiceLog.BindingsResolved(logger, environments.Count, semanticIds.Count, bindings.Count);
        return new MetadataEnvironmentBindingsResponse
        {
            RequestedAt = _timeProvider.GetUtcNow(),
            Environments = environments,
            Bindings = bindings,
        };
    }

    public async Task<MetadataReleasePackage> CreateReleasePackageAsync(
        CreateMetadataReleasePackageRequest request,
        string createdBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateEnvironment(request.SourceEnvironment);

        var targetEnvironments = NormalizeRequiredList(
            request.TargetEnvironments,
            nameof(request.TargetEnvironments),
            MaxBindingEnvironments);
        var semanticIds = NormalizeRequiredList(request.SemanticIds, nameof(request.SemanticIds), MaxPackageEntries);
        var provenance = NormalizeOptionalList(request.Provenance, nameof(request.Provenance));

        using var activity = ActivitySource.StartActivity("honua.metadata.release.package.create", ActivityKind.Internal);
        activity?.SetTag("metadata.source_environment", request.SourceEnvironment);
        activity?.SetTag("metadata.target_environment.count", targetEnvironments.Count);
        activity?.SetTag("metadata.semantic_id.count", semanticIds.Count);

        var sourceSnapshot = request.DesiredRevision is long desiredRevision
            ? await snapshotReader.GetByRevisionAsync(request.SourceEnvironment, desiredRevision, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException(
                    $"Metadata v2 environment '{request.SourceEnvironment}' does not have revision '{desiredRevision.ToString(CultureInfo.InvariantCulture)}'.")
            : await snapshotReader.GetCurrentAsync(request.SourceEnvironment, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new KeyNotFoundException(
                    $"Metadata v2 environment '{request.SourceEnvironment}' does not have an active revision.");

        var targetSnapshots = new Dictionary<string, MetadataV2GraphSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var targetEnvironment in targetEnvironments)
        {
            var snapshot = await snapshotReader.GetCurrentAsync(targetEnvironment, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException(
                    $"Metadata v2 environment '{targetEnvironment}' does not have an active revision.");
            targetSnapshots[targetEnvironment] = snapshot;
        }

        var entries = new List<MetadataReleaseEntry>(semanticIds.Count);
        foreach (var semanticId in semanticIds)
        {
            var artifact = ResolveArtifact(sourceSnapshot, semanticId)
                ?? throw new KeyNotFoundException(
                    $"Semantic artifact '{semanticId}' was not found in source environment '{sourceSnapshot.Graph.Environment}'.");

            var targetStates = new List<MetadataReleaseTargetState>(targetEnvironments.Count);
            foreach (var targetEnvironment in targetEnvironments)
            {
                var binding = ProjectBinding(targetSnapshots[targetEnvironment], semanticId);
                targetStates.Add(new MetadataReleaseTargetState
                {
                    Environment = targetEnvironment,
                    CurrentMetadataRevision = binding.Revision,
                    CurrentContentVersionId = binding.ContentVersionId,
                    BindingState = binding.State,
                    BindingSummary = binding,
                });
            }

            var requestedContentVersionId = string.IsNullOrWhiteSpace(request.DesiredContentVersionId)
                ? null
                : request.DesiredContentVersionId!.Trim();
            var desiredContentVersionId = string.IsNullOrWhiteSpace(artifact.ContentVersionId)
                ? requestedContentVersionId
                : artifact.ContentVersionId;
            var desiredProvenance = provenance.Count > 0 ? provenance : artifact.Provenance;

            entries.Add(new MetadataReleaseEntry
            {
                SemanticId = semanticId,
                ArtifactKind = artifact.Kind,
                ResourceType = artifact.Resource?.Type ?? artifact.ParentResource?.Type,
                SourceField = ToSourceFieldSummary(artifact),
                DesiredMetadataRevision = request.DesiredRevision ?? sourceSnapshot.Revision,
                DesiredContentVersionId = desiredContentVersionId,
                DesiredProvenance = desiredProvenance,
                ChangeClass = ResolveChangeClass(request, semanticId),
                TargetStates = targetStates,
                DependentSemanticIds = ResolveDependencies(artifact),
                Status = MetadataReleaseEntryStatus.Draft,
            });
        }

        var now = _timeProvider.GetUtcNow();
        var packageId = Guid.NewGuid();
        var packageKey = string.IsNullOrWhiteSpace(request.PackageKey)
            ? BuildPackageKey(request, now, packageId)
            : request.PackageKey!.Trim();
        var metadata = new MetadataV2ObjectMetadata
        {
            Id = packageId.ToString("D"),
            Name = packageKey,
            Namespace = string.IsNullOrWhiteSpace(request.Namespace) ? null : request.Namespace.Trim(),
            Title = string.IsNullOrWhiteSpace(request.Title) ? packageKey : request.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Summary) ? null : request.Summary.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
            Generation = 1,
            Labels = new Dictionary<string, string>
            {
                ["sourceEnvironment"] = sourceSnapshot.Graph.Environment,
                ["sourceRevision"] = sourceSnapshot.Revision.ToString(CultureInfo.InvariantCulture),
            },
            Annotations = new Dictionary<string, string>
            {
                ["metadata.honua.io/sourceEtag"] = sourceSnapshot.Etag,
            },
        };

        var package = new MetadataReleasePackage
        {
            PackageId = packageId,
            Metadata = metadata,
            SourceEnvironment = sourceSnapshot.Graph.Environment,
            SourceRevision = sourceSnapshot.Revision,
            SourceEtag = sourceSnapshot.Etag,
            TargetEnvironments = targetEnvironments,
            Entries = entries,
            Status = MetadataReleasePackageStatus.Draft,
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? "system" : createdBy.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        var stored = await packageStore.CreateAsync(package, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("metadata.package_id", stored.PackageId);
        activity?.SetTag("metadata.source_revision", stored.SourceRevision);
        MetadataReleaseServiceLog.PackageCreated(
            logger,
            stored.PackageId,
            stored.SourceEnvironment,
            stored.SourceRevision,
            stored.TargetEnvironments.Count,
            stored.Entries.Count);
        return stored;
    }

    public Task<MetadataReleasePackage?> GetReleasePackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default)
    {
        if (packageId == Guid.Empty)
        {
            throw new ArgumentException("Package id is required.", nameof(packageId));
        }

        return packageStore.GetAsync(packageId, cancellationToken);
    }

    public async Task<MetadataReleasePackageListResponse> ListReleasePackagesAsync(
        MetadataReleasePackageListFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var limit = Math.Clamp(filter.Limit <= 0 ? DefaultListLimit : filter.Limit, 1, MaxListLimit);
        var offset = Math.Max(0, filter.Offset);
        var normalizedFilter = filter with { Limit = limit, Offset = offset };

        using var activity = ActivitySource.StartActivity("honua.metadata.release.package.list", ActivityKind.Internal);
        activity?.SetTag("metadata.list.limit", limit);
        activity?.SetTag("metadata.list.offset", offset);

        var items = await packageStore.ListAsync(normalizedFilter, cancellationToken).ConfigureAwait(false);
        activity?.SetTag("metadata.list.count", items.Count);
        MetadataReleaseServiceLog.PackagesListed(logger, items.Count, limit, offset);

        return new MetadataReleasePackageListResponse
        {
            GeneratedAt = _timeProvider.GetUtcNow(),
            Items = items,
            Count = items.Count,
            Limit = limit,
            Offset = offset,
        };
    }

    public async Task<GitOpsMetadataReleaseManifest?> GetGitOpsManifestAsync(
        Guid packageId,
        CancellationToken cancellationToken = default)
    {
        using var activity = ActivitySource.StartActivity("honua.metadata.release.manifest.export", ActivityKind.Internal);
        activity?.SetTag("metadata.package_id", packageId);

        var package = await GetReleasePackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return null;
        }

        var manifest = new GitOpsMetadataReleaseManifest
        {
            Metadata = package.Metadata,
            Spec = new GitOpsMetadataReleaseSpec
            {
                PackageId = package.PackageId,
                Source = new GitOpsMetadataReleaseSource
                {
                    Environment = package.SourceEnvironment,
                    Revision = package.SourceRevision,
                    ETag = package.SourceEtag,
                },
                Targets = package.TargetEnvironments
                    .Select(static environment => new GitOpsMetadataReleaseTarget { Environment = environment })
                    .ToArray(),
                Entries = package.Entries.Select(static entry => new GitOpsMetadataReleaseEntry
                {
                    SemanticId = entry.SemanticId,
                    ArtifactKind = entry.ArtifactKind,
                    ResourceType = entry.ResourceType,
                    SourceField = entry.SourceField,
                    DesiredMetadataRevision = entry.DesiredMetadataRevision,
                    DesiredContentVersionId = entry.DesiredContentVersionId,
                    DesiredProvenance = entry.DesiredProvenance,
                    ChangeClass = entry.ChangeClass,
                    TargetStates = entry.TargetStates,
                    DependentSemanticIds = entry.DependentSemanticIds,
                }).ToArray(),
            },
        };

        MetadataReleaseServiceLog.ManifestExported(logger, package.PackageId, package.Entries.Count);
        return manifest;
    }
}
