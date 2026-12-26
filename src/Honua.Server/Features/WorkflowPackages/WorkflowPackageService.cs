// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Orchestration;

namespace Honua.Server.Features.WorkflowPackages;

internal sealed partial class WorkflowPackageService(
    IWorkflowPackageStore store,
    IWorkflowNodeRegistry nodeRegistry,
    IGeoprocessingJobService geoprocessingJobService,
    TimeProvider clock,
    ILogger<WorkflowPackageService> logger,
    IWorkflowDefinitionStore? workflowDefinitionStore = null,
    WorkflowOrchestrationEngine? orchestrationEngine = null,
    IMetadataReleaseService? metadataReleaseService = null,
    WorkflowAuthorSecurityContextCapturer? authorSecurityContextCapturer = null)
{
    private const string WorkflowReleaseSourceEnvironment = "console";

    private const string WorkflowReleaseTargetEnvironment = "production";

    public Task<IReadOnlyList<WorkflowPackage>> ListPackagesAsync(CancellationToken cancellationToken)
        => store.ListPackagesAsync(cancellationToken);

    public Task<WorkflowPackage?> GetPackageAsync(string packageId, CancellationToken cancellationToken)
        => store.GetPackageAsync(packageId, cancellationToken);

    public Task<IReadOnlyList<WorkflowPackageVersion>> ListVersionsAsync(
        string packageId,
        CancellationToken cancellationToken)
        => store.ListVersionsAsync(packageId, cancellationToken);

    public Task<WorkflowPackageVersion?> GetVersionAsync(
        string packageId,
        int version,
        CancellationToken cancellationToken)
        => store.GetVersionAsync(packageId, version, cancellationToken);

    public async Task<WorkflowPackage> SavePackageAsync(
        SaveWorkflowPackageRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        EnsureSaveRequestIsValid(request);
        var now = clock.GetUtcNow();
        var requestedId = Normalize(request.PackageId);
        var packageId = requestedId ?? CreatePackageId(request.Name);
        var existing = requestedId is null
            ? null
            : await store.GetPackageAsync(requestedId, cancellationToken).ConfigureAwait(false);
        EnsureNewPackageIdIsValid(packageId, existing);

        var package = new WorkflowPackage
        {
            PackageId = packageId,
            Name = request.Name.Trim(),
            Description = Normalize(request.Description),
            Namespace = Normalize(request.Namespace),
            Graph = request.Graph,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
            CreatedBy = existing?.CreatedBy ?? ResolveActor(principal),
            UpdatedBy = ResolveActor(principal),
            LatestVersion = existing?.LatestVersion,
            Metadata = NormalizeMetadata(request.Metadata)
        };

        var saved = requestedId is null
            ? await store.TryCreatePackageAsync(package, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkflowPackageIdInUseException(packageId)
            : await store.SavePackageAsync(package, cancellationToken).ConfigureAwait(false);
        WorkflowPackageLog.PackageSaved(logger, saved.PackageId, saved.Graph.Nodes.Count);
        return saved;
    }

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

    public async Task<WorkflowPackage?> TryUpdatePackageAsync(
        SaveWorkflowPackageRequest request,
        DateTimeOffset expectedUpdatedAt,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        EnsureSaveRequestIsValid(request);
        var packageId = Normalize(request.PackageId)
            ?? throw new ArgumentException("packageId is required when updating a workflow package.", nameof(request));
        var existing = await store.GetPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.UpdatedAt != expectedUpdatedAt)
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
            CreatedBy = existing.CreatedBy ?? ResolveActor(principal),
            UpdatedBy = ResolveActor(principal),
            LatestVersion = existing.LatestVersion,
            Metadata = NormalizeMetadata(request.Metadata)
        };
        var saved = await store.TryUpdatePackageAsync(
            new WorkflowPackageUpdateRequest { Package = package, ExpectedUpdatedAt = expectedUpdatedAt },
            cancellationToken).ConfigureAwait(false);
        if (saved is not null)
        {
            WorkflowPackageLog.PackageSaved(logger, saved.PackageId, saved.Graph.Nodes.Count);
        }

        return saved;
    }

    public async Task<WorkflowPackageVersion> CreateVersionAsync(
        string packageId,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var package = await RequirePackageAsync(packageId, cancellationToken).ConfigureAwait(false);
        var validatedGraph = package.Graph;
        var validation = await ValidateGraphAsync(validatedGraph, principal, target: null, cancellationToken).ConfigureAwait(false);
        var hash = ComputePackageHash(validatedGraph);
        validation = validation with { PackageHash = hash };

        if (!validation.IsValid)
        {
            throw new WorkflowPackageValidationException(validation);
        }

        var version = await store
            .CreateVersionAsync(packageId, hash, validatedGraph, validation, ResolveActor(principal), cancellationToken)
            .ConfigureAwait(false);

        WorkflowPackageLog.PackageVersionCreated(logger, packageId, version.Version, hash);
        return version;
    }

    public async Task<WorkflowPackageValidationResult> ValidateVersionAsync(
        string packageId,
        int version,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var packageVersion = await RequireVersionAsync(packageId, version, cancellationToken).ConfigureAwait(false);
        return await ValidateGraphAsync(packageVersion.Graph, principal, target: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowDryRunResult> DryRunVersionAsync(
        string packageId,
        int version,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var packageVersion = await RequireVersionAsync(packageId, version, cancellationToken).ConfigureAwait(false);
        var validation = await ValidateGraphAsync(packageVersion.Graph, principal, target: null, cancellationToken).ConfigureAwait(false);
        var outputSchemas = await ResolveOutputSchemasAsync(packageVersion.Graph, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();

        if (!validation.IsValid)
        {
            return new WorkflowDryRunResult
            {
                Validation = validation,
                OutputSchemas = outputSchemas,
                Logs =
                [
                    new WorkflowDryRunLogEntry
                    {
                        Timestamp = now,
                        Level = "Warning",
                        Message = "Dry run skipped because validation failed."
                    }
                ],
                PackageHash = packageVersion.PackageHash
            };
        }

        await geoprocessingJobService.EnsureCallerAuthorizedAsync(
            principal,
            OperatorResourceType.Process,
            OperatorOperation.Execute,
            cancellationToken).ConfigureAwait(false);

        var hasDataBindings = WorkflowPackageGraphCompiler.HasCrossNodeDataBindings(packageVersion.Graph);
        ArtifactKind[] estimatedArtifacts;
        int estimatedSeconds;
        if (hasDataBindings)
        {
            estimatedArtifacts = ResolveArtifactKinds(outputSchemas);
            estimatedSeconds = Math.Max(1, packageVersion.Graph.Nodes.Count);
        }
        else
        {
            var plan = await CompileAnalysisPlanAsync(packageVersion, cancellationToken).ConfigureAwait(false);
            var dryRun = geoprocessingJobService.DryRunPlan(plan, principal);
            estimatedArtifacts = dryRun.EstimatedArtifacts.ToArray();
            estimatedSeconds = (int)Math.Ceiling(dryRun.EstimatedDurationSeconds);
            if (estimatedSeconds <= 0)
            {
                estimatedSeconds = Math.Max(1, packageVersion.Graph.Nodes.Count);
            }
        }

        var result = new WorkflowDryRunResult
        {
            Validation = validation,
            EstimatedDurationSeconds = estimatedSeconds,
            EstimatedCostWeight = Math.Max(1, packageVersion.Graph.Nodes.Count),
            OutputSchemas = outputSchemas,
            Logs =
            [
                new WorkflowDryRunLogEntry
                {
                    Timestamp = now,
                    Level = "Info",
                    Message = hasDataBindings
                        ? "Dry run completed against workflow graph bindings."
                        : "Dry run completed against the geoprocessing runtime."
                }
            ],
            Artifacts = estimatedArtifacts
                .Select(kind => new WorkflowDryRunArtifact
                {
                    ArtifactId = $"preview-{kind.ToString().ToLowerInvariant()}",
                    Kind = kind.ToString(),
                    Label = $"{kind} preview",
                    Schema = WorkflowSchemaMappings.FromArtifactKind(kind)
                })
                .ToArray(),
            PackageHash = packageVersion.PackageHash
        };

        WorkflowPackageLog.PackageDryRunCompleted(
            logger,
            packageId,
            version,
            result.EstimatedDurationSeconds);
        return result;
    }

    public async Task<WorkflowPublication> PublishVersionAsync(
        string packageId,
        int version,
        PublishWorkflowPackageRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.PublicationId)
            && !WorkflowPackageRequestLimits.IsValidIdentifier(request.PublicationId.Trim()))
        {
            throw new GeoprocessingValidationException(WorkflowPackageRequestLimits.IdentifierRule("publicationId"));
        }

        var packageVersion = await RequireVersionAsync(packageId, version, cancellationToken).ConfigureAwait(false);
        var eligibility = await ValidateGraphAsync(packageVersion.Graph, principal, request.Target, cancellationToken).ConfigureAwait(false);
        if (!eligibility.IsValid)
        {
            throw new WorkflowPackageValidationException(eligibility);
        }

        // Evaluate the mutating-process execution tier against the REQUESTING
        // principal at publication creation. Scheduled (cron/event) runs of this
        // publication later execute under a synthesized orchestrator principal that
        // bypasses the operator evaluator, so authoring time is the only point where a
        // real operator faces the ExecuteMutatingProcess gate for those runs. Manual
        // run paths are additionally gated at run creation / job submission.
        var compiledPlan = await CompileAnalysisPlanAsync(packageVersion, cancellationToken).ConfigureAwait(false);
        await geoprocessingJobService
            .EnsurePlanExecutionTierAuthorizedAsync(compiledPlan, principal, cancellationToken)
            .ConfigureAwait(false);

        var publicationId = string.IsNullOrWhiteSpace(request.PublicationId)
            ? $"wfp-{Guid.NewGuid():N}"
            : request.PublicationId.Trim();
        var existingPublication = await store.GetPublicationAsync(publicationId, cancellationToken).ConfigureAwait(false);
        if (existingPublication != null)
        {
            throw new WorkflowPublicationConflictException(publicationId);
        }

        var schedule = request.Target == WorkflowPublicationTarget.Schedule
            ? request.Schedule ?? packageVersion.Graph.Schedule
            : null;
        if (request.Target == WorkflowPublicationTarget.Schedule && schedule is null)
        {
            var result = WorkflowPackageValidationResult.Failed(
                [
                    new WorkflowPackageValidationFailure
                    {
                        Code = "MISSING_SCHEDULE",
                        Message = "Schedule publication requires a schedule declaration.",
                        FieldPath = "schedule"
                    }
                ],
                packageVersion.PackageHash);
            throw new WorkflowPackageValidationException(result);
        }

        // Each schedule publication owns its scheduler definition. Sharing one id per
        // package version let a later publish, disable, or delete replace the others.
        var workflowDefinitionId = request.Target == WorkflowPublicationTarget.Schedule
            ? ScheduleWorkflowDefinitionId(packageId, version, publicationId)
            : null;
        WorkflowDefinition? scheduleDefinition = null;
        if (request.Target == WorkflowPublicationTarget.Schedule)
        {
            // A Schedule publication's scheduler receipt is the compiled WorkflowDefinition
            // written to the IWorkflowDefinitionStore in the system database: that record is what
            // the cron scheduler enumerates. On a host without a system database
            // (OrchestrationServiceCollectionExtensions.AddOrchestration registers no store), a
            // skipped write would return a WorkflowPublication carrying a WorkflowDefinitionId and
            // an Active status for a definition that nothing would ever fire. Refuse up front
            // with the capability-unavailable receipt instead, the same contract geoprocessing
            // submission and the proposal control plane use.
            if (workflowDefinitionStore is null)
            {
                WorkflowPackageLog.SchedulePublicationRefusedWithoutDurableStore(
                    logger,
                    packageId,
                    version,
                    publicationId);
                throw new WorkflowPublicationDependencyUnavailableException();
            }

            if (schedule is null)
            {
                throw new InvalidOperationException("Schedule publication requires a schedule declaration.");
            }

            var definition = await CompileWorkflowDefinitionAsync(
                packageVersion,
                workflowDefinitionId!,
                packageId,
                schedule,
                request.Enabled && schedule.Enabled,
                cancellationToken).ConfigureAwait(false);

            // Persist the publishing human's per-layer authorization with the definition. This
            // stamps the enrichment source/dataset pins that later dispatch must enforce.
            definition = await BindRequesterLayerAuthorizationAsync(definition, principal, cancellationToken)
                .ConfigureAwait(false);

            // Capture the AUTHOR's row/field security identity here, the only point at which a
            // real principal is in hand for a scheduled workflow. Cron and event ticks create
            // runs under the synthesized orchestrator identity (role=admin), so without this the
            // run would either inherit admin visibility or, after the fail-closed change, be
            // refused outright. The capture — including the
            // managed-membership marker that lets a later triggered run fail closed
            // — is delegated to the author-security-context capturer, which
            // owns the RBAC/tenant/membership collaborators the capture needs.
            var capturer = authorSecurityContextCapturer ?? new WorkflowAuthorSecurityContextCapturer();
            scheduleDefinition = definition with
            {
                AuthorSecurityContext = await capturer
                    .CaptureAsync(principal, cancellationToken)
                    .ConfigureAwait(false)
            };
        }

        var processId = request.Target == WorkflowPublicationTarget.ProcessEndpoint
            ? Normalize(request.ProcessId) ?? $"workflow.{Slug(packageId)}.v{version.ToString(CultureInfo.InvariantCulture)}"
            : null;

        var provenance = BuildProvenance(packageVersion, publicationId, request.Target, processId);
        var publication = new WorkflowPublication
        {
            PublicationId = publicationId,
            PackageId = packageId,
            PackageVersion = version,
            PackageHash = packageVersion.PackageHash,
            Target = request.Target,
            Status = request.Enabled ? WorkflowPublicationStatus.Active : WorkflowPublicationStatus.Disabled,
            ProcessId = processId,
            Schedule = schedule,
            WorkflowDefinitionId = workflowDefinitionId,
            EndpointPath = $"/api/v1/console/workflow-publications/{publicationId}/runs",
            Eligibility = eligibility,
            CreatedAt = clock.GetUtcNow(),
            CreatedBy = ResolveActor(principal),
            Provenance = provenance
        };

        // Persist the publication row before the scheduler definition. A failed insert then
        // cannot leave a cron that no publication references. The first definition write is
        // dormant. After it lands, the row is read again and the trigger is armed only when
        // that row is still active, so a concurrent delete or disable cannot observe an
        // enabled cron for a publication that is already gone or turned off. A failed write
        // removes the row and the definition.
        await using var hold = scheduleDefinition is null
            ? null
            : await HoldScheduleChangesAsync(packageId, cancellationToken).ConfigureAwait(false);
        var workToken = hold?.WorkToken ?? cancellationToken;
        var saved = await store.SavePublicationAsync(publication, workToken).ConfigureAwait(false);
        if (scheduleDefinition is not null)
        {
            try
            {
                await workflowDefinitionStore!.SetAsync(
                    WithTriggerEnabled(scheduleDefinition, enabled: false),
                    workToken).ConfigureAwait(false);
                saved = await ReconcileArmedScheduleAsync(saved, scheduleDefinition, workToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await CompensateFailedSchedulePublishAsync(publication, scheduleDefinition, ex).ConfigureAwait(false);
                throw;
            }
        }

        if (scheduleDefinition?.Trigger?.Enabled == true && saved.Status == WorkflowPublicationStatus.Active)
        {
            await SupersedeEarlierSchedulesAsync(saved, workToken).ConfigureAwait(false);
        }

        WorkflowPackageLog.PackagePublished(logger, packageId, version, publicationId, request.Target.ToString());

        await EmitMetadataReleaseArtifactAsync(saved, principal, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    // A package keeps one armed schedule, so a republished workflow fires once per occurrence. The new
    // publication is already armed. Only publications created before it are disabled, so two concurrent
    // publishes cannot disable each other; a failure here leaves the earlier one running and is logged.
    private Task SupersedeEarlierSchedulesAsync(WorkflowPublication current, CancellationToken cancellationToken)
        => SupersedeSchedulesAsync(
            current,
            publication => IsCreatedBefore(publication, current),
            cancellationToken);

    private async Task SupersedeSchedulesAsync(
        WorkflowPublication current,
        Func<WorkflowPublication, bool> shouldSupersede,
        CancellationToken cancellationToken)
    {
        var publications = await store.ListPublicationsAsync(current.PackageId, cancellationToken).ConfigureAwait(false);
        foreach (var other in publications.Where(publication =>
                     publication.Target == WorkflowPublicationTarget.Schedule
                     && publication.Status == WorkflowPublicationStatus.Active
                     && shouldSupersede(publication)))
        {
            try
            {
                await SetHeldPublicationStatusAsync(other, WorkflowPublicationStatus.Disabled, cancellationToken)
                    .ConfigureAwait(false);
                WorkflowPackageLog.SchedulePublicationSuperseded(logger, other.PublicationId, current.PublicationId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                WorkflowPackageLog.SchedulePublicationSupersedeFailed(logger, other.PublicationId, current.PublicationId, ex);
            }
        }
    }

    // Creation time, then publication id, gives every pair of publications one order.
    private static bool IsCreatedBefore(WorkflowPublication candidate, WorkflowPublication current)
        => candidate.CreatedAt != current.CreatedAt
            ? candidate.CreatedAt < current.CreatedAt
            : string.CompareOrdinal(candidate.PublicationId, current.PublicationId) < 0;

    // A metadata-release failure must not fail a publication that is already saved.
    private async Task EmitMetadataReleaseArtifactAsync(
        WorkflowPublication publication,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (metadataReleaseService is null)
        {
            return;
        }

        try
        {
            var releaseRequest = new CreateWorkflowReleasePackageRequest
            {
                SemanticId = $"workflow.{Slug(publication.PackageId)}",
                PackageId = publication.PackageId,
                PackageVersion = publication.PackageVersion,
                PackageHash = publication.PackageHash,
                PublicationId = publication.PublicationId,
                SourceEnvironment = WorkflowReleaseSourceEnvironment,
                TargetEnvironments = [WorkflowReleaseTargetEnvironment],
                Title = $"Workflow {publication.PackageId} v{publication.PackageVersion.ToString(CultureInfo.InvariantCulture)}",
            };

            var releasePackage = await metadataReleaseService
                .CreateWorkflowReleasePackageAsync(releaseRequest, ResolveActor(principal) ?? "system", cancellationToken)
                .ConfigureAwait(false);

            WorkflowPackageLog.WorkflowReleaseArtifactEmitted(
                logger,
                publication.PackageId,
                publication.PackageVersion,
                publication.PublicationId,
                releasePackage.PackageId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The publication is already persisted; surface the failure for observability but do
            // not roll the publish back. The release artifact can be re-emitted out of band.
            WorkflowPackageLog.WorkflowReleaseArtifactFailed(
                logger,
                publication.PackageId,
                publication.PackageVersion,
                publication.PublicationId,
                ex);
        }
    }

    public Task<IReadOnlyList<WorkflowPublication>> ListPublicationsAsync(
        string? packageId,
        CancellationToken cancellationToken)
        => store.ListPublicationsAsync(packageId, cancellationToken);

    // Deleting a schedule publication removes its definition so the scheduler cannot keep firing it.
    public Task<WorkflowPublication?> DeletePublicationAsync(
        string publicationId,
        CancellationToken cancellationToken)
        => ChangePublicationAsync(publicationId, async (existing, workToken) =>
        {
            await SyncScheduleDefinitionAsync(existing, remove: true, enabled: false, workToken).ConfigureAwait(false);
            return await store.DeletePublicationAsync(publicationId, workToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkflowPublication?> SetPublicationStatusAsync(
        string publicationId,
        WorkflowPublicationStatus status,
        CancellationToken cancellationToken)
        => ChangePublicationAsync(
            publicationId,
            async (existing, workToken) =>
            {
                var updated = await SetHeldPublicationStatusAsync(existing, status, workToken).ConfigureAwait(false);
                if (existing.Target == WorkflowPublicationTarget.Schedule
                    && status == WorkflowPublicationStatus.Active
                    && updated?.Status == WorkflowPublicationStatus.Active)
                {
                    await SupersedeSchedulesAsync(
                        updated,
                        publication => !string.Equals(publication.PublicationId, updated.PublicationId, StringComparison.Ordinal),
                        workToken).ConfigureAwait(false);
                }

                return updated;
            },
            cancellationToken);

    private async Task<WorkflowPublication?> SetHeldPublicationStatusAsync(
        WorkflowPublication existing,
        WorkflowPublicationStatus status,
        CancellationToken cancellationToken)
    {
        await SyncScheduleDefinitionAsync(
            existing,
            remove: false,
            enabled: status == WorkflowPublicationStatus.Active,
            cancellationToken).ConfigureAwait(false);
        return await store.SetPublicationStatusAsync(existing.PublicationId, status, cancellationToken).ConfigureAwait(false);
    }

    private async Task SyncScheduleDefinitionAsync(
        WorkflowPublication publication,
        bool remove,
        bool enabled,
        CancellationToken cancellationToken)
    {
        if (publication.Target != WorkflowPublicationTarget.Schedule
            || string.IsNullOrWhiteSpace(publication.WorkflowDefinitionId)
            || workflowDefinitionStore is null)
        {
            return;
        }

        if (IsLegacySharedScheduleDefinitionId(
                publication.PackageId,
                publication.PackageVersion,
                publication.WorkflowDefinitionId))
        {
            publication = await MigrateLegacySharedScheduleAsync(publication, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(publication.WorkflowDefinitionId))
        {
            return;
        }

        if (remove)
        {
            await workflowDefinitionStore.DeleteAsync(publication.WorkflowDefinitionId, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The store is read again when it changed in between, so a definition removed meanwhile is never recreated.
        WorkflowDefinition? definition;
        do
        {
            definition = await workflowDefinitionStore.GetAsync(publication.WorkflowDefinitionId, cancellationToken).ConfigureAwait(false);
        }
        while (definition?.Trigger is not null
            && !await workflowDefinitionStore.TryReplaceAsync(
                definition,
                definition with { Trigger = definition.Trigger with { Enabled = enabled }, UpdatedAt = clock.GetUtcNow() },
                cancellationToken).ConfigureAwait(false));

        if (definition?.Trigger is null)
        {
            if (enabled)
            {
                await store.SetPublicationStatusAsync(
                    publication.PublicationId, WorkflowPublicationStatus.Disabled, cancellationToken).ConfigureAwait(false);
                throw new WorkflowPublicationScheduleMissingException(publication.PublicationId);
            }
        }
    }

    public async Task<WorkflowPublicationRunResult> RunPublicationAsync(
        string publicationId,
        RunWorkflowPublicationRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var publication = await store.GetPublicationAsync(publicationId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Workflow publication '{publicationId}' was not found.");

        if (publication.Status != WorkflowPublicationStatus.Active)
        {
            throw new InvalidOperationException($"Workflow publication '{publicationId}' is disabled.");
        }

        var version = await RequireVersionAsync(
            publication.PackageId,
            publication.PackageVersion,
            cancellationToken).ConfigureAwait(false);

        var provenance = BuildRunProvenance(publication.Provenance, request.Parameters);

        // Enforce process-execute authorization for every run path. The console
        // endpoint group already requires admin, but the schedule path must not
        // silently bypass operator-level authorization if the endpoint policy is
        // ever relaxed (the orchestration engine submits step jobs under a
        // synthesized system principal).
        await geoprocessingJobService.EnsureCallerAuthorizedAsync(
            principal,
            OperatorResourceType.Process,
            OperatorOperation.Execute,
            cancellationToken).ConfigureAwait(false);

        if (publication.Target == WorkflowPublicationTarget.Schedule && orchestrationEngine != null)
        {
            var runSchedule = publication.Schedule ?? version.Graph.Schedule ?? new WorkflowSchedule { CronExpression = "0 0 * * *" };
            var definition = await CompileWorkflowDefinitionAsync(
                version,
                publication.WorkflowDefinitionId ?? ScheduleWorkflowDefinitionId(
                    publication.PackageId,
                    publication.PackageVersion,
                    publication.PublicationId),
                publication.PackageId,
                runSchedule,
                runSchedule.Enabled,
                cancellationToken).ConfigureAwait(false);
            var run = await orchestrationEngine
                .CreateManualRunAsync(definition, new(request.IdempotencyKey, principal, provenance), cancellationToken)
                .ConfigureAwait(false);

            WorkflowPackageLog.PackagePublicationRunStarted(
                logger,
                publication.PackageId,
                publication.PackageVersion,
                publication.PublicationId,
                run.RunId);

            return new WorkflowPublicationRunResult
            {
                PublicationId = publication.PublicationId,
                PackageId = publication.PackageId,
                PackageVersion = publication.PackageVersion,
                Target = publication.Target,
                WorkflowRunId = run.RunId,
                Provenance = provenance
            };
        }

        var plan = await CompileAnalysisPlanAsync(version, cancellationToken).ConfigureAwait(false);
        var job = await geoprocessingJobService
            .SubmitJobAsync(plan, request.IdempotencyKey, principal, provenance, cancellationToken)
            .ConfigureAwait(false);

        WorkflowPackageLog.PackagePublicationRunStarted(
            logger,
            publication.PackageId,
            publication.PackageVersion,
            publication.PublicationId,
            job.OperationId);

        return new WorkflowPublicationRunResult
        {
            PublicationId = publication.PublicationId,
            PackageId = publication.PackageId,
            PackageVersion = publication.PackageVersion,
            Target = publication.Target,
            JobId = job.OperationId,
            Provenance = provenance
        };
    }

    // Run parameters are nested under the workflow namespace and never stored under their bare names.
    internal static Dictionary<string, string> BuildRunProvenance(
        IReadOnlyDictionary<string, string> publicationProvenance,
        IReadOnlyDictionary<string, string>? requestParameters)
    {
        var provenance = new Dictionary<string, string>(publicationProvenance, StringComparer.Ordinal);
        if (requestParameters is not { Count: > 0 })
        {
            return provenance;
        }

        foreach (var entry in requestParameters)
        {
            // Reserved workflow provenance keys are stamped server-side from the
            // publication. Skip caller-supplied overrides so jobs/runs keep accurate
            // package/version/hash traceability.
            if (string.IsNullOrWhiteSpace(entry.Key) || WorkflowPackageMetadataKeys.IsReserved(entry.Key))
            {
                continue;
            }

            provenance[WorkflowPackageMetadataKeys.RunParameterPrefix + entry.Key.Trim()] = entry.Value;
        }

        return provenance;
    }

    private async Task<WorkflowPackageValidationResult> ValidateGraphAsync(
        WorkflowGraph graph,
        ClaimsPrincipal principal,
        WorkflowPublicationTarget? target,
        CancellationToken cancellationToken)
    {
        var hash = ComputePackageHash(graph);
        var definitions = await GetNodeDefinitionLookupAsync(cancellationToken).ConfigureAwait(false);
        var structural = WorkflowPackageGraphValidator.Validate(graph, definitions, hash);
        var failures = structural.Failures.ToList();
        var warnings = structural.Warnings.ToList();

        ValidateTargetEligibility(graph, definitions, target, failures);

        if (failures.Count == 0)
        {
            try
            {
                await geoprocessingJobService.EnsureCallerAuthorizedAsync(
                    principal,
                    OperatorResourceType.Process,
                    OperatorOperation.Execute,
                    cancellationToken).ConfigureAwait(false);
                var plan = await CompileAnalysisPlanAsync(graph, hash, cancellationToken).ConfigureAwait(false);
                var planValidation = geoprocessingJobService.ValidatePlan(plan, principal);
                var dataBoundInputFieldPaths = WorkflowPackageGraphCompiler.BuildDataBoundInputFieldPaths(graph, plan);
                warnings.AddRange(planValidation.Warnings);
                failures.AddRange(planValidation.Violations
                    .Where(violation => !IsDataBoundInputTypeValidation(violation, dataBoundInputFieldPaths))
                    .Where(violation => !IsDirectSubmitOnlyValidation(
                        violation,
                        target,
                        orchestrationEngine is not null))
                    .Select(violation => new WorkflowPackageValidationFailure
                    {
                        Code = violation.Code,
                        Message = violation.Message,
                        FieldPath = violation.FieldPath
                    }));
                if (failures.Count == 0 && graph.Nodes.Any(node => node.ForEach is not null))
                {
                    await geoprocessingJobService.EnsurePlanExecutionTierAuthorizedAsync(plan, principal, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (WorkflowPackageValidationException ex)
            {
                failures.AddRange(ex.Result.Failures);
                warnings.AddRange(ex.Result.Warnings);
            }
        }

        return failures.Count == 0
            ? WorkflowPackageValidationResult.Success(hash, warnings)
            : WorkflowPackageValidationResult.Failed(failures, hash, warnings);
    }

    private static bool IsDataBoundInputTypeValidation(
        GeoprocessingValidationFailure violation,
        HashSet<string> dataBoundInputFieldPaths)
        => string.Equals(violation.Code, "INVALID_PARAMETER_VALUE", StringComparison.Ordinal)
           && violation.FieldPath != null
           && dataBoundInputFieldPaths.Contains(violation.FieldPath);

    // A schedule without an orchestration engine must keep the direct-submit diagnostic, and a protocol-only process always blocks.
    internal static bool IsDirectSubmitOnlyValidation(
        GeoprocessingValidationFailure violation,
        WorkflowPublicationTarget? target,
        bool orchestrationAvailable)
        => violation.Code is "MULTI_STEP_NOT_EXECUTABLE" or "GEOPROCESS_STEP_NOT_FIRST"
            or "NO_EXECUTABLE_STEP"
            || violation.Code == "WORKFLOW_ONLY_PROCESS"
            && (target is null
                || target == WorkflowPublicationTarget.Schedule && orchestrationAvailable);

    private static void ValidateTargetEligibility(
        WorkflowGraph graph,
        IReadOnlyDictionary<string, WorkflowNodeDefinition> definitions,
        WorkflowPublicationTarget? target,
        List<WorkflowPackageValidationFailure> failures)
    {
        if (target is null)
        {
            return;
        }

        // Job and process-endpoint publications compile to a single dispatched geoprocessing
        // job, which cannot resolve cross-step artifact bindings. Graphs that wire data between
        // nodes must publish to a Schedule target so the orchestration engine can chain outputs.
        if (target is WorkflowPublicationTarget.Job or WorkflowPublicationTarget.ProcessEndpoint
            && WorkflowPackageGraphCompiler.HasCrossNodeDataBindings(graph))
        {
            failures.Add(new WorkflowPackageValidationFailure
            {
                Code = "UNSUPPORTED_DATA_BINDING_TARGET",
                Message = $"Publication target '{target}' cannot resolve cross-node data bindings; publish data-wired workflows to a Schedule target.",
                FieldPath = "graph.edges"
            });
        }

        ValidateExecutionTarget(graph, target.Value, failures);

        foreach (var node in graph.Nodes)
        {
            if (!definitions.TryGetValue(node.NodeTypeId, out var definition))
            {
                continue;
            }

            var supported = target switch
            {
                WorkflowPublicationTarget.Job => definition.CapabilityFlags.SupportsJob,
                WorkflowPublicationTarget.Schedule => definition.CapabilityFlags.SupportsSchedule,
                WorkflowPublicationTarget.ProcessEndpoint => definition.CapabilityFlags.SupportsProcessEndpoint,
                _ => false
            };

            if (!supported)
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "UNSUPPORTED_PUBLICATION_TARGET",
                    Message = $"Node '{node.NodeId}' cannot be published to target '{target}'.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
            }
        }
    }

    private static void ValidateExecutionTarget(
        WorkflowGraph graph,
        WorkflowPublicationTarget target,
        List<WorkflowPackageValidationFailure> failures)
    {
        if (target is WorkflowPublicationTarget.Job or WorkflowPublicationTarget.ProcessEndpoint
            && (graph.Nodes.Any(node => node.HasExecutionSettings())
                || graph.Edges.Any(edge => edge.Kind == WorkflowEdgeKind.Failure)))
        {
            failures.Add(new WorkflowPackageValidationFailure
            {
                Code = "UNSUPPORTED_EXECUTION_TARGET",
                Message = $"Publication target '{target}' cannot honour node execution settings or Failure edges; use a Schedule target.",
                FieldPath = "graph"
            });
        }
    }

    private async Task<IReadOnlyDictionary<string, WorkflowNodeDefinition>> GetNodeDefinitionLookupAsync(
        CancellationToken cancellationToken)
    {
        var snapshot = await nodeRegistry.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Nodes.ToDictionary(node => node.NodeTypeId, StringComparer.Ordinal);
    }

    private async Task<AnalysisPlan> CompileAnalysisPlanAsync(
        WorkflowPackageVersion version,
        CancellationToken cancellationToken)
        => await CompileAnalysisPlanAsync(version.Graph, version.PackageHash, cancellationToken).ConfigureAwait(false);

    private async Task<AnalysisPlan> CompileAnalysisPlanAsync(
        WorkflowGraph graph,
        string packageHash,
        CancellationToken cancellationToken)
    {
        var definitions = await GetNodeDefinitionLookupAsync(cancellationToken).ConfigureAwait(false);
        var failures = new List<WorkflowPackageValidationFailure>();
        var steps = new List<AnalysisPlanStep>();
        var outputs = new HashSet<ArtifactKind>();

        foreach (var node in graph.Nodes)
        {
            if (!definitions.TryGetValue(node.NodeTypeId, out var definition) ||
                !ProcessCatalogWorkflowNodeProvider.TryGetProcessId(node.NodeTypeId, out var processId))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "UNSUPPORTED_NODE_COMPILER",
                    Message = $"Node '{node.NodeId}' does not have a compiler for geoprocessing execution.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
                continue;
            }

            outputs.UnionWith(definition.OutputSchemas
                .Select(output =>
                    Enum.TryParse<ArtifactKind>(output.Name, ignoreCase: false, out var kind)
                        ? (ArtifactKind?)kind
                        : null)
                .Where(kind => kind.HasValue)
                .Select(kind => kind.GetValueOrDefault()));

            steps.Add(new AnalysisPlanStep
            {
                StepId = node.NodeId,
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = processId,
                Inputs = WorkflowPackageGraphCompiler.BuildStepInputs(node, graph),
                DependsOn = graph.Edges
                    .Where(edge => edge.Kind != WorkflowEdgeKind.Failure &&
                                   string.Equals(edge.TargetNodeId, node.NodeId, StringComparison.Ordinal))
                    .Select(edge => edge.SourceNodeId)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
            });
        }

        if (failures.Count > 0)
        {
            throw new WorkflowPackageValidationException(
                WorkflowPackageValidationResult.Failed(failures, packageHash));
        }

        return WorkflowPackageGraphCompiler.ExpandForEachPlan(new AnalysisPlan
        {
            PlanId = $"workflow-package:{packageHash[..Math.Min(packageHash.Length, 16)]}",
            IntentId = "workflow-package",
            Steps = steps,
            Outputs = outputs.Count == 0 ? [ArtifactKind.File] : outputs.ToArray()
        }, graph);
    }

    private async Task<WorkflowDefinition> CompileWorkflowDefinitionAsync(
        WorkflowPackageVersion version,
        string workflowDefinitionId,
        string packageName,
        WorkflowSchedule schedule,
        bool triggerEnabled,
        CancellationToken cancellationToken)
    {
        var definitions = await GetNodeDefinitionLookupAsync(cancellationToken).ConfigureAwait(false);
        var steps = new List<WorkflowStepDefinition>();
        var failures = new List<WorkflowPackageValidationFailure>();

        foreach (var node in version.Graph.Nodes)
        {
            if (!definitions.TryGetValue(node.NodeTypeId, out var definition) ||
                !ProcessCatalogWorkflowNodeProvider.TryGetProcessId(node.NodeTypeId, out var processId))
            {
                failures.Add(new WorkflowPackageValidationFailure
                {
                    Code = "UNSUPPORTED_NODE_COMPILER",
                    Message = $"Node '{node.NodeId}' cannot be compiled into a scheduled workflow definition.",
                    FieldPath = $"graph.nodes[{node.NodeId}].nodeTypeId"
                });
                continue;
            }

            var outputs = definition.OutputSchemas
                .Select(output => Enum.TryParse<ArtifactKind>(output.Name, out var kind) ? kind : ArtifactKind.File)
                .Distinct()
                .ToArray();
            steps.Add(new WorkflowStepDefinition
            {
                StepId = node.NodeId,
                Plan = new AnalysisPlan
                {
                    PlanId = $"{workflowDefinitionId}:{node.NodeId}",
                    IntentId = "workflow-package",
                    Steps =
                    [
                        new AnalysisPlanStep
                        {
                            StepId = node.NodeId,
                            Kind = AnalysisPlanStepKind.Geoprocess,
                            ProcessId = processId,
                            Inputs = WorkflowPackageGraphCompiler.BuildStepInputs(node, version.Graph)
                        }
                    ],
                    Outputs = outputs.Length == 0 ? [ArtifactKind.File] : outputs
                },
                DependsOn = version.Graph.Edges
                    .Where(edge => string.Equals(edge.TargetNodeId, node.NodeId, StringComparison.Ordinal))
                    .Select(edge => edge.SourceNodeId)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                InputBindings = WorkflowPackageGraphCompiler.BuildStepInputBindings(version.Graph, node.NodeId),
                FailureDependsOn = version.Graph.Edges
                    .Where(edge => edge.Kind == WorkflowEdgeKind.Failure && edge.TargetNodeId == node.NodeId)
                    .Select(edge => edge.SourceNodeId).Distinct(StringComparer.Ordinal).ToArray(),
                RetryPolicy = node.RetryPolicy,
                FailurePolicy = node.FailurePolicy,
                TimeoutSeconds = node.TimeoutSeconds,
                Condition = node.Condition,
                ForEach = node.ForEach
            });
        }

        if (failures.Count > 0)
        {
            throw new WorkflowPackageValidationException(
                WorkflowPackageValidationResult.Failed(failures, version.PackageHash));
        }

        WorkflowPackageGraphCompiler.ValidateScheduledCatalogBindings(steps, version.PackageHash);

        var now = clock.GetUtcNow();
        return new WorkflowDefinition
        {
            WorkflowId = workflowDefinitionId,
            Name = packageName,
            Description = $"Workflow package {version.PackageId} v{version.Version}",
            Steps = steps,
            Trigger = new WorkflowTrigger
            {
                Kind = WorkflowTriggerKind.Cron,
                CronExpression = schedule.CronExpression,
                TimeZone = schedule.TimeZone,
                Enabled = triggerEnabled
            },
            CreatedAt = now,
            UpdatedAt = now,
            Metadata = BuildProvenance(version, workflowDefinitionId, WorkflowPublicationTarget.Schedule, processId: null)
        };
    }

    // The publisher's layer binding is stored on the definition, because later ticks run under an admin identity.
    private async Task<WorkflowDefinition> BindRequesterLayerAuthorizationAsync(
        WorkflowDefinition definition,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        WorkflowStepDefinition[]? boundSteps = null;
        for (var index = 0; index < definition.Steps.Count; index++)
        {
            var step = definition.Steps[index];
            var boundPlan = await geoprocessingJobService
                .EnsurePlanExecutionTierAuthorizedAsync(step.Plan, principal, cancellationToken)
                .ConfigureAwait(false);
            if (ReferenceEquals(boundPlan, step.Plan))
            {
                continue;
            }

            boundSteps ??= [.. definition.Steps];
            boundSteps[index] = step with { Plan = boundPlan };
        }

        return boundSteps is null ? definition : definition with { Steps = boundSteps };
    }

    private async Task<IReadOnlyList<WorkflowNodePortSchema>> ResolveOutputSchemasAsync(
        WorkflowGraph graph,
        CancellationToken cancellationToken)
    {
        var definitions = await GetNodeDefinitionLookupAsync(cancellationToken).ConfigureAwait(false);
        return graph.Nodes
            .SelectMany(node => definitions.TryGetValue(node.NodeTypeId, out var definition)
                ? definition.OutputSchemas
                : Array.Empty<WorkflowNodePortSchema>())
            .ToArray();
    }

    private static ArtifactKind[] ResolveArtifactKinds(
        IReadOnlyList<WorkflowNodePortSchema> outputSchemas)
    {
        var kinds = new HashSet<ArtifactKind>();
        kinds.UnionWith(outputSchemas
            .Select(schema =>
                Enum.TryParse<ArtifactKind>(schema.Name, ignoreCase: false, out var kind)
                    ? (ArtifactKind?)kind
                    : null)
            .Where(kind => kind.HasValue)
            .Select(kind => kind.GetValueOrDefault()));

        return kinds.Count == 0 ? [ArtifactKind.File] : kinds.ToArray();
    }

    private async Task<WorkflowPackage> RequirePackageAsync(
        string packageId,
        CancellationToken cancellationToken)
        => await store.GetPackageAsync(packageId, cancellationToken).ConfigureAwait(false)
           ?? throw new KeyNotFoundException($"Workflow package '{packageId}' was not found.");

    private async Task<WorkflowPackageVersion> RequireVersionAsync(
        string packageId,
        int version,
        CancellationToken cancellationToken)
        => await store.GetVersionAsync(packageId, version, cancellationToken).ConfigureAwait(false)
           ?? throw new KeyNotFoundException($"Workflow package '{packageId}' version {version} was not found.");

    private static Dictionary<string, string> BuildProvenance(
        WorkflowPackageVersion version,
        string publicationId,
        WorkflowPublicationTarget target,
        string? processId)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WorkflowPackageMetadataKeys.PackageId] = version.PackageId,
            [WorkflowPackageMetadataKeys.PackageVersion] = version.Version.ToString(CultureInfo.InvariantCulture),
            [WorkflowPackageMetadataKeys.PublicationId] = publicationId,
            [WorkflowPackageMetadataKeys.PackageHash] = version.PackageHash,
            [WorkflowPackageMetadataKeys.Target] = target.ToString()
        };

        if (!string.IsNullOrWhiteSpace(processId))
        {
            metadata[WorkflowPackageMetadataKeys.ProcessId] = processId;
        }

        return metadata;
    }

    private async Task<WorkflowPublication> ReconcileArmedScheduleAsync(
        WorkflowPublication published,
        WorkflowDefinition armedDefinition,
        CancellationToken cancellationToken)
    {
        var definitionId = armedDefinition.WorkflowId;
        var current = await store.GetPublicationAsync(published.PublicationId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await workflowDefinitionStore!.DeleteAsync(definitionId, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Workflow publication '{published.PublicationId}' was removed before its schedule could be armed.");
        }

        if (current.Status != WorkflowPublicationStatus.Active || armedDefinition.Trigger?.Enabled != true)
        {
            return current;
        }

        await workflowDefinitionStore!.SetAsync(armedDefinition, cancellationToken).ConfigureAwait(false);
        var after = await store.GetPublicationAsync(published.PublicationId, cancellationToken).ConfigureAwait(false);
        if (after is null)
        {
            await workflowDefinitionStore.DeleteAsync(definitionId, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Workflow publication '{published.PublicationId}' was removed before its schedule could be armed.");
        }

        if (after.Status != WorkflowPublicationStatus.Active)
        {
            await workflowDefinitionStore.SetAsync(
                WithTriggerEnabled(armedDefinition, enabled: false),
                cancellationToken).ConfigureAwait(false);
        }

        return after;
    }

    private static WorkflowDefinition WithTriggerEnabled(WorkflowDefinition definition, bool enabled)
    {
        if (definition.Trigger is null || definition.Trigger.Enabled == enabled)
        {
            return definition;
        }

        return definition with { Trigger = definition.Trigger with { Enabled = enabled } };
    }

    // The shared trigger is deleted only after no publication still references it.
    private async Task<WorkflowPublication> MigrateLegacySharedScheduleAsync(
        WorkflowPublication publication,
        CancellationToken cancellationToken)
    {
        var legacyId = publication.WorkflowDefinitionId!;
        var shared = await workflowDefinitionStore!.GetAsync(legacyId, cancellationToken).ConfigureAwait(false);
        if (shared?.Trigger is { Enabled: true })
        {
            shared = shared with
            {
                Trigger = shared.Trigger with { Enabled = false },
                UpdatedAt = clock.GetUtcNow()
            };
            await workflowDefinitionStore.SetAsync(shared, cancellationToken).ConfigureAwait(false);
        }

        var siblings = await store.ListPublicationsAsync(publication.PackageId, cancellationToken).ConfigureAwait(false);
        foreach (var sibling in siblings)
        {
            if (sibling.Target != WorkflowPublicationTarget.Schedule
                || !string.Equals(sibling.WorkflowDefinitionId, legacyId, StringComparison.Ordinal))
            {
                continue;
            }

            var isolatedId = ScheduleWorkflowDefinitionId(
                sibling.PackageId,
                sibling.PackageVersion,
                sibling.PublicationId);
            var armSibling = !string.Equals(sibling.PublicationId, publication.PublicationId, StringComparison.Ordinal)
                && sibling.Status == WorkflowPublicationStatus.Active
                && sibling.Schedule?.Enabled != false;
            if (shared is not null)
            {
                var trigger = shared.Trigger;
                if (trigger is not null && sibling.Schedule is { } schedule)
                {
                    trigger = trigger with
                    {
                        Enabled = armSibling,
                        CronExpression = schedule.CronExpression,
                        TimeZone = string.IsNullOrWhiteSpace(schedule.TimeZone) ? trigger.TimeZone : schedule.TimeZone
                    };
                }
                else if (trigger is not null)
                {
                    trigger = trigger with { Enabled = armSibling };
                }

                await workflowDefinitionStore.SetAsync(
                    shared with
                    {
                        WorkflowId = isolatedId,
                        Trigger = trigger,
                        UpdatedAt = clock.GetUtcNow()
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            await store.TryReplaceWorkflowDefinitionIdAsync(
                sibling.PublicationId,
                legacyId,
                isolatedId,
                cancellationToken).ConfigureAwait(false);
        }

        var stillShared = await store.ListPublicationsAsync(publication.PackageId, cancellationToken).ConfigureAwait(false);
        if (!stillShared.Any(item => string.Equals(item.WorkflowDefinitionId, legacyId, StringComparison.Ordinal)))
        {
            await workflowDefinitionStore.DeleteAsync(legacyId, cancellationToken).ConfigureAwait(false);
        }

        return await store.GetPublicationAsync(publication.PublicationId, cancellationToken).ConfigureAwait(false)
            ?? publication with
            {
                WorkflowDefinitionId = ScheduleWorkflowDefinitionId(
                    publication.PackageId,
                    publication.PackageVersion,
                    publication.PublicationId)
            };
    }

    // Rows that still store the shared definition id must be split before disable or delete.
    internal static string LegacyScheduleWorkflowDefinitionId(string packageId, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        return $"workflow-package:{packageId}:v{version.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static bool IsLegacySharedScheduleDefinitionId(string packageId, int version, string? definitionId)
        => string.Equals(
            definitionId,
            LegacyScheduleWorkflowDefinitionId(packageId, version),
            StringComparison.Ordinal);

    // Two schedule publications of the same version must not share a trigger.
    internal static string ScheduleWorkflowDefinitionId(string packageId, int version, string publicationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        return $"workflow-package:{packageId}:v{version.ToString(CultureInfo.InvariantCulture)}:{publicationId}";
    }

    private static string ComputePackageHash(WorkflowGraph graph)
        => WorkflowPackageGraphHasher.Compute(graph);

    private static void EnsureSaveRequestIsValid(SaveWorkflowPackageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Workflow package name is required.", nameof(request));
        }

        if (request.Graph is null)
        {
            throw new ArgumentException("Workflow package graph is required.", nameof(request));
        }

        if (WorkflowPackageRequestLimits.FindExceededLimit(request) is { } exceeded)
        {
            throw new ArgumentException(exceeded);
        }
    }

    // Drafts saved before ids were restricted keep their id, so they stay editable.
    private static void EnsureNewPackageIdIsValid(string packageId, WorkflowPackage? existing)
    {
        if (existing is null && !WorkflowPackageRequestLimits.IsValidIdentifier(packageId))
        {
            throw new ArgumentException(WorkflowPackageRequestLimits.IdentifierRule("packageId"));
        }
    }

    private const int MaxGeneratedIdSlugLength = 48;

    private static string CreatePackageId(string name)
    {
        var slug = Slug(name);
        var shortSlug = slug[..Math.Min(MaxGeneratedIdSlugLength, slug.Length)].TrimEnd('-');
        return $"pkg-{shortSlug}-{Guid.NewGuid():N}";
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "workflow" : slug;
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Dictionary<string, string> NormalizeMetadata(IReadOnlyDictionary<string, string>? metadata)
        => metadata == null
            ? new Dictionary<string, string>()
            : metadata
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    private static string? ResolveActor(ClaimsPrincipal principal)
        => principal.Identity?.Name
           ?? principal.FindFirst("sub")?.Value
           ?? principal.FindFirst("client_id")?.Value;
}

internal sealed class WorkflowPackageValidationException(WorkflowPackageValidationResult result)
    : InvalidOperationException("Workflow package validation failed.")
{
    public WorkflowPackageValidationResult Result { get; } = result;
}

internal sealed class WorkflowPackageIdInUseException(string packageId)
    : InvalidOperationException($"Workflow package '{packageId}' already exists.");

internal sealed class WorkflowPublicationConflictException(string publicationId)
    : InvalidOperationException($"Workflow publication '{publicationId}' already exists.")
{
    public string PublicationId { get; } = publicationId;
}

internal sealed class WorkflowPublicationChangeInProgressException()
    : InvalidOperationException("Another change to this workflow package's publications is in progress. Try again.");

// The server stopped while the publication was being stored, so it has no schedule that could be armed.
internal sealed class WorkflowPublicationScheduleMissingException(string publicationId)
    : InvalidOperationException(
        $"Workflow publication '{publicationId}' has no stored schedule, so it was disabled. Delete it and publish the workflow again.");

// Publish is refused when the durable store was never composed, and this exception carries no licence receipt.
internal sealed class WorkflowPublicationDependencyUnavailableException()
    : Exception(CapabilityUnavailableCodes.DurableWorkflowPublicationDetail);
