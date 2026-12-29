// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Migration.Services;

// Scoped collaborators are resolved per call so a request handler and the long-lived batch service do not capture scoped lifetimes.
public sealed partial class MigrationBatchOrchestrator : IMigrationBatchOrchestrator
{

    internal static readonly TimeSpan MissingProgressGraceWindow = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, byte> ActiveRelationshipApplies = new(StringComparer.Ordinal);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MigrationBatchOrchestrator> _logger;

    public MigrationBatchOrchestrator(
        IServiceScopeFactory scopeFactory,
        ILogger<MigrationBatchOrchestrator> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MigrationBatchRunRecord> StartAsync(
        MigrationBatchStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceKind);
        if (request.Layers is null || request.Layers.Count == 0)
        {
            throw new ArgumentException("A batch footprint must contain at least one layer.", nameof(request));
        }

        var batchId = Guid.NewGuid().ToString("N")[..16];
        ValidateDependencies(request.Layers);
        var ordered = OrderLayers(request.Layers);
        var now = DateTimeOffset.UtcNow;

        var children = new List<MigrationBatchChildRecord>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var spec = ordered[i];
            children.Add(new MigrationBatchChildRecord
            {
                BatchId = batchId,
                Ordinal = i,
                SourceResourceId = spec.SourceResourceId,
                ServiceUrl = spec.ServiceUrl,
                SourceLayerId = spec.LayerId,
                TableName = spec.TableName,
                TargetSchema = spec.TargetSchema,
                ServiceName = spec.Target?.ServiceName ?? spec.ServiceName,
                Target = spec.Target,
                DependsOn = spec.DependsOn,
                Status = MigrationBatchChildStatus.Pending,
                UpdatedAt = now
            });
        }

        // Account for every construct discovered on the source against the selection before any child
        // is queued. A caller that requires full fidelity gets a refusal instead of a batch that is
        // already known not to be one.
        var accounting = MigrationServiceConstructAccountant.Account(
            request.SourceKind,
            request.ManifestBody,
            ToSelection(ordered));
        if (request.RequireFullFidelity && (!accounting.Executed || accounting.IsBlocking))
        {
            Log.BatchRefusedByConstructAccounting(_logger, request.SourceKind, accounting.Differences.Length);
            throw new MigrationConstructAccountingRefusedException(accounting);
        }

        var applyRelationships = request.ApplyRelationships && !string.IsNullOrWhiteSpace(request.ManifestBody);
        // The manifest is kept whenever it was accounted, so the terminal verdict replays the same
        // accounting; an unreadable manifest is kept only for relationship apply to report as unparseable.
        var persistManifest = applyRelationships || accounting.Executed;
        var record = new MigrationBatchRunRecord
        {
            BatchId = batchId,
            SourceKind = request.SourceKind,
            SourceUrl = request.SourceUrl,
            SourceDisplayName = request.SourceDisplayName,
            Status = MigrationBatchRunStatus.Running,
            StartedAt = now,
            TotalChildren = children.Count,
            ApplyRelationships = applyRelationships
        };

        await using var scope = _scopeFactory.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IMigrationBatchRunCatalog>();
        var created = await catalog.CreateAsync(
            record,
            persistManifest ? request.ManifestBody : null,
            children,
            cancellationToken).ConfigureAwait(false);

        Log.BatchStarted(_logger, created.BatchId, created.SourceKind, created.TotalChildren, applyRelationships);

        // Queue the first ready children immediately so callers see progress
        // without waiting for the background advance tick.
        var advanced = await AdvanceCoreAsync(scope.ServiceProvider, created.BatchId, cancellationToken).ConfigureAwait(false);
        return advanced ?? created;
    }

    public async Task<MigrationBatchRunRecord?> AdvanceAsync(
        string batchId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await AdvanceCoreAsync(scope.ServiceProvider, batchId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MigrationBatchRunRecord?> AdvanceCoreAsync(
        IServiceProvider services,
        string batchId,
        CancellationToken cancellationToken)
    {
        var catalog = services.GetRequiredService<IMigrationBatchRunCatalog>();
        var jobManager = services.GetRequiredService<IDistributedImportJobManager>();

        var batch = await catalog.GetAsync(batchId, cancellationToken).ConfigureAwait(false);
        if (batch is null)
        {
            return null;
        }

        if (batch.Status is MigrationBatchRunStatus.Succeeded
            or MigrationBatchRunStatus.Failed
            or MigrationBatchRunStatus.Cancelled
            or MigrationBatchRunStatus.NeedsReview)
        {
            return batch;
        }

        var children = (await catalog.GetChildrenAsync(batchId, cancellationToken).ConfigureAwait(false))
            .OrderBy(static c => c.Ordinal)
            .ToList();

        // 1. Reconcile running children against their per-layer import jobs.
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.Status != MigrationBatchChildStatus.Running || string.IsNullOrWhiteSpace(child.JobId))
            {
                continue;
            }

            var progress = await jobManager.ProgressStore.GetProgressAsync(child.JobId!, cancellationToken).ConfigureAwait(false);
            var mapped = MapChildStatus(progress?.Status);
            var statusNote = progress?.ErrorMessage;
            if (mapped is null)
            {
                if (progress is not null || DateTimeOffset.UtcNow - child.UpdatedAt < MissingProgressGraceWindow)
                {
                    continue; // still in flight or within missing-progress grace window
                }

                mapped = MigrationBatchChildStatus.Failed;
                statusNote = "Import job progress expired or could not be found.";
            }

            // The child's per-layer fidelity verdict is copied onto the durable child row here,
            // while the job's progress record (24 h TTL) still holds it, so the service-level fold
            // below never depends on expiring job state.
            var updated = await catalog.UpdateChildAsync(
                batchId,
                child.Ordinal,
                mapped.Value,
                child.JobId,
                progress?.PublishedLayerId,
                statusNote,
                DateTimeOffset.UtcNow,
                progress?.FidelityVerdict,
                cancellationToken).ConfigureAwait(false);
            if (updated is not null)
            {
                children[i] = updated;
            }
        }

        // 2. Queue the next ready children (dependencies satisfied, no blocking failure).
        // A dependency is satisfied once its layer has published, which a review-routed
        // (NeedsReview) layer has. Counting only Succeeded stranded every dependent of a review-routed
        // origin layer as pending forever, so the batch never reached a terminal status and never
        // reported a verdict. The review-routed layer still blocks the service-level verdict.
        var publishedIds = children
            .Where(static c => c.Status is MigrationBatchChildStatus.Succeeded or MigrationBatchChildStatus.NeedsReview)
            .Select(static c => c.SourceResourceId)
            .ToHashSet(StringComparer.Ordinal);
        var hasBlockingFailure = children.Any(static c =>
            c.Status is MigrationBatchChildStatus.Failed or MigrationBatchChildStatus.Cancelled);
        var hasRunning = children.Any(static c => c.Status == MigrationBatchChildStatus.Running);

        if (!hasBlockingFailure && !hasRunning)
        {
            // Sequential execution: queue the first pending child whose dependencies
            // are all satisfied. One child in flight at a time keeps the batch
            // deterministic and bounds load on the source service.
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child.Status != MigrationBatchChildStatus.Pending)
                {
                    continue;
                }

                if (!child.DependsOn.All(publishedIds.Contains))
                {
                    continue;
                }

                var jobId = await QueueChildAsync(jobManager, child, batch.ApplyRelationships, cancellationToken).ConfigureAwait(false);
                var queued = await catalog.UpdateChildAsync(
                    batchId,
                    child.Ordinal,
                    MigrationBatchChildStatus.Running,
                    jobId,
                    null,
                    null,
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (queued is not null)
                {
                    children[i] = queued;
                }

                Log.ChildQueued(_logger, batchId, child.Ordinal, child.SourceResourceId, jobId);
                break;
            }
        }

        // 3. Roll up counts and batch status.
        return await RollUpAsync(
            new RollUpContext { Services = services, Catalog = catalog, Batch = batch, Children = children },
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct RollUpContext
    {
        public required IServiceProvider Services { get; init; }
        public required IMigrationBatchRunCatalog Catalog { get; init; }
        public required MigrationBatchRunRecord Batch { get; init; }
        public required List<MigrationBatchChildRecord> Children { get; init; }
    }

    private readonly record struct RollUpCounts
    {
        public required int Succeeded { get; init; }
        public required int Failed { get; init; }
        public required int Cancelled { get; init; }
        public required int Running { get; init; }
        public required int Pending { get; init; }
        public bool HasBlockingFailure => Failed > 0 || Cancelled > 0;
        public bool IsTerminal => (Running == 0 && Pending == 0) || (HasBlockingFailure && Running == 0);
        public bool StrandedByDependencies => !IsTerminal && Running == 0 && Pending > 0 && !HasBlockingFailure;
    }

    private readonly record struct RollUpOutcome
    {
        public required MigrationBatchRunStatus Status { get; init; }
        public DateTimeOffset? CompletedAt { get; init; }
        public required bool RelationshipsApplied { get; init; }
        public string? Note { get; init; }
        public MigrationFidelityEvaluation? Fidelity { get; init; }
    }

    private async Task<MigrationBatchRunRecord?> RollUpAsync(RollUpContext context, CancellationToken cancellationToken)
    {
        var counts = ComputeCounts(context.Children);
        var outcome = await ResolveRollUpOutcomeAsync(context, counts, cancellationToken).ConfigureAwait(false);
        if (outcome is null)
        {
            return context.Batch;
        }

        return await context.Catalog.UpdateBatchAsync(
            context.Batch.BatchId,
            outcome.Value.Status,
            counts.Succeeded,
            counts.Failed,
            counts.Cancelled,
            outcome.Value.CompletedAt,
            outcome.Value.RelationshipsApplied != context.Batch.RelationshipsApplied ? outcome.Value.RelationshipsApplied : null,
            outcome.Value.Note,
            outcome.Value.Fidelity?.Verdict,
            outcome.Value.Fidelity?.Differences,
            cancellationToken).ConfigureAwait(false);
    }

    private Task<RollUpOutcome?> ResolveRollUpOutcomeAsync(
        RollUpContext context,
        RollUpCounts counts,
        CancellationToken cancellationToken)
    {
        if (counts.StrandedByDependencies)
        {
            return Task.FromResult<RollUpOutcome?>(new RollUpOutcome
            {
                Status = MigrationBatchRunStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                RelationshipsApplied = context.Batch.RelationshipsApplied,
                Note = "Batch stopped because remaining pending layers have unsatisfiable or cyclic dependencies."
            });
        }

        if (counts.IsTerminal)
        {
            return RollUpTerminalAsync(context, counts, cancellationToken);
        }

        return Task.FromResult<RollUpOutcome?>(new RollUpOutcome
        {
            Status = MigrationBatchRunStatus.Running,
            RelationshipsApplied = context.Batch.RelationshipsApplied,
            Note = context.Batch.StatusNote
        });
    }

    private static RollUpCounts ComputeCounts(List<MigrationBatchChildRecord> children)
        => new()
        {
            Succeeded = children.Count(static c => c.Status == MigrationBatchChildStatus.Succeeded),
            Failed = children.Count(static c => c.Status == MigrationBatchChildStatus.Failed),
            Cancelled = children.Count(static c => c.Status == MigrationBatchChildStatus.Cancelled),
            Running = children.Count(static c => c.Status == MigrationBatchChildStatus.Running),
            Pending = children.Count(static c => c.Status == MigrationBatchChildStatus.Pending)
        };

    private async Task<RollUpOutcome?> RollUpTerminalAsync(
        RollUpContext context,
        RollUpCounts counts,
        CancellationToken cancellationToken)
    {
        var batch = context.Batch;
        var relationshipApplyRequested = batch.ApplyRelationships && !batch.RelationshipsApplied;
        var manifestBody = await context.Catalog.GetManifestBodyAsync(batch.BatchId, cancellationToken).ConfigureAwait(false);
        var applyState = await TryRunTerminalRelationshipApplyAsync(
            context,
            (relationshipApplyRequested, counts.HasBlockingFailure, manifestBody),
            cancellationToken).ConfigureAwait(false);
        if (applyState is null)
        {
            return null;
        }

        var (relationshipApply, relationshipsApplied, note) = applyState.Value;
        var fidelity = EvaluateTerminalFidelity(batch, manifestBody, (context.Children, relationshipApplyRequested, relationshipApply));
        var (status, finalNote) = ResolveTerminalStatus(counts, fidelity, note);
        Log.BatchFidelityVerdict(_logger, batch.BatchId, status, fidelity.Verdict, fidelity.Differences.Length);
        return new RollUpOutcome
        {
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow,
            RelationshipsApplied = relationshipsApplied,
            Note = finalNote,
            Fidelity = fidelity
        };
    }

    private async Task<(RelationshipApplyResult Result, bool Applied, string? Note)?> TryRunTerminalRelationshipApplyAsync(
        RollUpContext context,
        (bool Requested, bool HasBlockingFailure, string? ManifestBody) options,
        CancellationToken cancellationToken)
    {
        var batch = context.Batch;
        if (!options.Requested)
        {
            return (RelationshipApplyResult.NotExecuted(null), batch.RelationshipsApplied, batch.StatusNote);
        }

        if (options.HasBlockingFailure)
        {
            var reason = "a layer import failed or was cancelled, so the batch stopped before relationship apply.";
            return (RelationshipApplyResult.NotExecuted(reason), batch.RelationshipsApplied, batch.StatusNote);
        }

        if (!ActiveRelationshipApplies.TryAdd(batch.BatchId, 0))
        {
            return null;
        }

        try
        {
            var latest = await context.Catalog.GetAsync(batch.BatchId, cancellationToken).ConfigureAwait(false);
            if (latest is not null && (latest.RelationshipsApplied || IsTerminalStatus(latest.Status)))
            {
                return null;
            }

            return await ExecuteClaimedRelationshipApplyAsync(
                (context, options.ManifestBody), cancellationToken).ConfigureAwait(false);
        }
        finally { ActiveRelationshipApplies.TryRemove(batch.BatchId, out _); }
    }

    private async Task<(RelationshipApplyResult Result, bool Applied, string? Note)?> ExecuteClaimedRelationshipApplyAsync(
        (RollUpContext Context, string? ManifestBody) state,
        CancellationToken cancellationToken)
    {
        var (context, manifestBody) = state;
        var batch = context.Batch;
        var claimStore = context.Catalog as IMigrationBatchRelationshipClaimStore;
        if (claimStore is not null &&
            !await claimStore.TryClaimRelationshipApplyAsync(batch.BatchId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var applied = false;
        try
        {
            var result = await ApplyRelationshipsAsync(
                context.Services, batch, manifestBody, context.Children, cancellationToken).ConfigureAwait(false);
            applied = result.Executed;
            return (result, result.Executed, result.Note ?? batch.StatusNote);
        }
        finally
        {
            if (!applied && claimStore is not null)
            {
                await ReleaseRelationshipClaimBestEffortAsync(claimStore, batch.BatchId).ConfigureAwait(false);
            }
        }
    }

    private async Task ReleaseRelationshipClaimBestEffortAsync(IMigrationBatchRelationshipClaimStore claimStore, string batchId)
    {
        try
        {
            await claimStore.ReleaseRelationshipApplyClaimAsync(batchId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.RelationshipClaimReleaseFailed(_logger, batchId, ex);
        }
    }

    private static MigrationFidelityEvaluation EvaluateTerminalFidelity(
        MigrationBatchRunRecord batch,
        string? manifestBody,
        (List<MigrationBatchChildRecord> Children, bool Requested, RelationshipApplyResult Result) applyInfo)
        => MigrationBatchFidelityEvaluator.Evaluate(new MigrationBatchFidelityInput
        {
            Children = applyInfo.Children,
            RelationshipApplyRequested = applyInfo.Requested,
            RelationshipApplyExecuted = applyInfo.Result.Executed,
            RelationshipApplyNotExecutedReason = applyInfo.Result.NotExecutedReason,
            Relationships = applyInfo.Result.Outcomes,
            ConstructAccounting = MigrationServiceConstructAccountant.Account(
                batch.SourceKind,
                manifestBody,
                ToConstructSelection(applyInfo.Children))
        });

    private static (MigrationBatchRunStatus Status, string? Note) ResolveTerminalStatus(
        RollUpCounts counts,
        MigrationFidelityEvaluation fidelity,
        string? note)
    {
        if (counts.Failed > 0)
        {
            return (MigrationBatchRunStatus.Failed, note);
        }

        if (counts.Cancelled > 0)
        {
            return (MigrationBatchRunStatus.Cancelled, note);
        }

        if (fidelity.IsBlocking)
        {
            var blockingNote = string.IsNullOrWhiteSpace(note)
                ? fidelity.BlockingReason
                : $"{note} {fidelity.BlockingReason}";
            return (MigrationBatchRunStatus.NeedsReview, blockingNote);
        }

        return (MigrationBatchRunStatus.Succeeded, note);
    }

    private async Task<RelationshipApplyResult> ApplyRelationshipsAsync(
        IServiceProvider services,
        MigrationBatchRunRecord batch,
        string? manifestBody,
        IReadOnlyList<MigrationBatchChildRecord> children,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(manifestBody))
        {
            return RelationshipApplyResult.NotExecuted(
                "the batch manifest body was not found.",
                "Relationship-apply skipped: batch manifest body was not found.");
        }

        MigrationManifestArtifact? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestBody, MigrationEvidencePackJsonContext.Default.MigrationManifestArtifact);
        }
        catch (JsonException ex)
        {
            Log.RelationshipManifestInvalid(_logger, batch.BatchId, ex);
            return RelationshipApplyResult.NotExecuted(
                "the batch manifest could not be parsed.",
                "Relationship-apply skipped: batch manifest could not be parsed.");
        }

        if (manifest is null)
        {
            return RelationshipApplyResult.NotExecuted(
                "the batch manifest was empty.",
                "Relationship-apply skipped: batch manifest was empty.");
        }

        var publishedLayerMap = children
            .Where(static c => c.PublishedLayerId.HasValue)
            .GroupBy(static c => c.SourceResourceId, StringComparer.Ordinal)
            .ToDictionary(
                static g => g.Key,
                static g => g.First().PublishedLayerId!.Value,
                StringComparer.Ordinal);

        var importService = services.GetRequiredService<IGeoservicesImportService>();
        var graphStore = services.GetService<IMetadataV2GraphStore>();

        var outcomes = await importService.ApplyRelationshipsAsync(
            manifest,
            publishedLayerMap,
            graphStore,
            cancellationToken).ConfigureAwait(false);

        var applied = outcomes.Count(static o => o.Outcome == MigrationCatalogWriteOutcome.Created);
        Log.RelationshipsApplied(_logger, batch.BatchId, outcomes.Length, applied);
        return new RelationshipApplyResult(
            Executed: true,
            Note: $"Relationship-apply complete: {applied} created, {outcomes.Length - applied} skipped/existing across {outcomes.Length} relationship(s).",
            Outcomes: outcomes,
            NotExecutedReason: null);
    }

    private static async Task<string> QueueChildAsync(
        IDistributedImportJobManager jobManager,
        MigrationBatchChildRecord child,
        bool applyRelationships,
        CancellationToken cancellationToken)
    {
        // The job identity derives from the batch child instead of being minted per call.
        // Advancing is re-entrant (StartAsync and the background tick both advance) and a crash can
        // land between queueing the job and recording its id on the child row, so a fresh id queued a
        // second import of the same layer into the same table. A derived id lets a repeat call
        // recognise the job it already queued: once a worker has picked it up it is left alone; while
        // it is still queued it is queued again, which cannot strand the child on a lost enqueue and is
        // harmless otherwise because the single-leader worker skips a job that is already terminal.
        var jobId = BuildChildJobId(child.BatchId, child.Ordinal);
        var existing = await jobManager.ProgressStore.GetProgressAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Status != GeoservicesImportStatus.Queued)
        {
            return jobId;
        }

        var importRequest = new GeoservicesImportRequest
        {
            JobId = jobId,
            DeferRelationshipApplyToBatch = applyRelationships,
            ServiceUrl = child.ServiceUrl,
            LayerId = child.SourceLayerId,
            TableName = child.TableName,
            TargetSchema = child.TargetSchema,
            AutoPublish = true,
            ServiceName = child.ServiceName,
            TenantId = child.Target?.TenantId,
            Target = child.Target
        };

        var progress = GeoservicesImportProgress.CreateInitial(
            jobId,
            child.ServiceUrl,
            child.SourceLayerId,
            child.TableName) with
        {
            ServiceName = child.ServiceName
        };

        await jobManager.SubmitAsync(importRequest, progress, cancellationToken).ConfigureAwait(false);
        return jobId;
    }

    public static MigrationConstructSelection[] ToConstructSelection(IEnumerable<MigrationBatchChildRecord> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        return children
            .Select(static child => ConstructSelection(child.SourceResourceId, child.TargetSchema, child.TableName))
            .ToArray();
    }

    private static MigrationConstructSelection[] ToSelection(IEnumerable<MigrationBatchLayerSpec> layers)
        => layers
            .Select(static layer => ConstructSelection(layer.SourceResourceId, layer.TargetSchema, layer.TableName))
            .ToArray();

    private static MigrationConstructSelection ConstructSelection(string sourceResourceId, string? targetSchema, string tableName)
        => new()
        {
            SourceResourceId = sourceResourceId,
            TargetTable = string.IsNullOrWhiteSpace(targetSchema) ? tableName : $"{targetSchema}.{tableName}"
        };

    internal static string BuildChildJobId(string batchId, int ordinal)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{batchId}:{ordinal}")));
        return Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    private static bool IsTerminalStatus(MigrationBatchRunStatus status)
        => status is MigrationBatchRunStatus.Succeeded
            or MigrationBatchRunStatus.Failed
            or MigrationBatchRunStatus.Cancelled
            or MigrationBatchRunStatus.NeedsReview;

    private static MigrationBatchChildStatus? MapChildStatus(GeoservicesImportStatus? status) => status switch
    {
        null => null,
        GeoservicesImportStatus.Completed => MigrationBatchChildStatus.Succeeded,
        GeoservicesImportStatus.Failed => MigrationBatchChildStatus.Failed,
        GeoservicesImportStatus.Cancelled => MigrationBatchChildStatus.Cancelled,
        GeoservicesImportStatus.NeedsReview => MigrationBatchChildStatus.NeedsReview,
        _ => null // still in flight
    };

    private static void ValidateDependencies(IReadOnlyList<MigrationBatchLayerSpec> layers)
    {
        var byId = new Dictionary<string, MigrationBatchLayerSpec>(StringComparer.Ordinal);
        foreach (var layer in layers)
        {
            byId[layer.SourceResourceId] = layer;
        }

        foreach (var layer in byId.Values)
        {
            foreach (var dep in layer.DependsOn)
            {
                if (!byId.ContainsKey(dep))
                {
                    throw new ArgumentException(
                        $"Layer '{layer.SourceResourceId}' depends on unknown layer '{dep}'.",
                        nameof(layers));
                }
            }
        }

        var state = new CycleCheckState(byId, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        foreach (var id in byId.Keys)
        {
            EnsureAcyclic(id, state);
        }
    }

    private readonly record struct CycleCheckState(
        IReadOnlyDictionary<string, MigrationBatchLayerSpec> ById,
        HashSet<string> Visited,
        HashSet<string> OnStack);

    private static void EnsureAcyclic(string id, CycleCheckState state)
    {
        if (state.Visited.Contains(id))
        {
            return;
        }

        if (!state.OnStack.Add(id))
        {
            throw new ArgumentException($"Layer dependencies contain a cycle involving '{id}'.");
        }

        foreach (var dep in state.ById[id].DependsOn)
        {
            EnsureAcyclic(dep, state);
        }

        state.OnStack.Remove(id);
        state.Visited.Add(id);
    }

    private static List<MigrationBatchLayerSpec> OrderLayers(IReadOnlyList<MigrationBatchLayerSpec> layers)
    {
        var byId = new Dictionary<string, MigrationBatchLayerSpec>(StringComparer.Ordinal);
        var inputIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < layers.Count; i++)
        {
            // Last write wins on duplicate ids; index preserves first appearance.
            byId[layers[i].SourceResourceId] = layers[i];
            inputIndex.TryAdd(layers[i].SourceResourceId, i);
        }

        var ordered = new List<MigrationBatchLayerSpec>(layers.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);

        // Visit in stable input order so the output is deterministic.
        foreach (var spec in layers.OrderBy(s => inputIndex[s.SourceResourceId]))
        {
            Visit(spec.SourceResourceId, byId, inputIndex, visited, onStack, ordered);
        }

        return ordered;
    }

    private static void Visit(
        string id,
        IReadOnlyDictionary<string, MigrationBatchLayerSpec> byId,
        IReadOnlyDictionary<string, int> inputIndex,
        HashSet<string> visited,
        HashSet<string> onStack,
        List<MigrationBatchLayerSpec> ordered)
    {
        if (visited.Contains(id) || !byId.TryGetValue(id, out var spec))
        {
            return;
        }

        if (!onStack.Add(id))
        {
            // Cycle: stop recursing; the node will be emitted when the stack unwinds.
            return;
        }

        foreach (var dep in spec.DependsOn.Where(byId.ContainsKey).OrderBy(d => inputIndex[d]))
        {
            Visit(dep, byId, inputIndex, visited, onStack, ordered);
        }

        onStack.Remove(id);
        if (visited.Add(id))
        {
            ordered.Add(spec);
        }
    }

    // A requested relationship apply that never reached the catalog writer is a blocking omission.
    private readonly record struct RelationshipApplyResult(
        bool Executed,
        string? Note,
        MigrationRelationshipApplyOutcome[] Outcomes,
        string? NotExecutedReason)
    {
        public static RelationshipApplyResult NotExecuted(string? reason, string? note = null)
            => new(Executed: false, Note: note, Outcomes: [], NotExecutedReason: reason);
    }

    private static partial class Log
    {
        [LoggerMessage(7980, LogLevel.Information,
            "Migration batch {BatchId} started (source={SourceKind}, children={ChildCount}, applyRelationships={ApplyRelationships})")]
        public static partial void BatchStarted(ILogger logger, string batchId, string sourceKind, int childCount, bool applyRelationships);

        [LoggerMessage(7981, LogLevel.Information,
            "Migration batch {BatchId} queued child {Ordinal} ({SourceResourceId}) as import job {JobId}")]
        public static partial void ChildQueued(ILogger logger, string batchId, int ordinal, string sourceResourceId, string jobId);

        [LoggerMessage(7982, LogLevel.Information,
            "Migration batch {BatchId} applied relationships: {OutcomeCount} outcome(s), {AppliedCount} created")]
        public static partial void RelationshipsApplied(ILogger logger, string batchId, int outcomeCount, int appliedCount);

        [LoggerMessage(7983, LogLevel.Warning,
            "Migration batch {BatchId} manifest could not be parsed for relationship-apply")]
        public static partial void RelationshipManifestInvalid(ILogger logger, string batchId, Exception exception);

        [LoggerMessage(7979, LogLevel.Information,
            "Migration batch {BatchId} finished {Status} with fidelity verdict {FidelityVerdict} ({DifferenceCount} difference(s))")]
        public static partial void BatchFidelityVerdict(
            ILogger logger, string batchId, MigrationBatchRunStatus status, string fidelityVerdict, int differenceCount);

        [LoggerMessage(7958, LogLevel.Information,
            "Migration batch refused before apply: construct accounting for source {SourceKind} reported {DifferenceCount} difference(s) and full fidelity was required")]
        public static partial void BatchRefusedByConstructAccounting(ILogger logger, string sourceKind, int differenceCount);

        [LoggerMessage(7858, LogLevel.Warning,
            "Migration batch {BatchId} failed to release relationship-apply claim after apply error")]
        public static partial void RelationshipClaimReleaseFailed(ILogger logger, string batchId, Exception exception);
    }
}
