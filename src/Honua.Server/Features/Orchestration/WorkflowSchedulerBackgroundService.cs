// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Orchestration.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Infrastructure;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Features.Orchestration;

internal sealed class WorkflowSchedulerScheduledTickHandler(WorkflowSchedulerBackgroundService service)
    : Honua.Core.Features.ControlPlane.Abstractions.IScheduledTickHandler
{
    public Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind Kind
        => Honua.Core.Features.ControlPlane.Abstractions.ScheduledTickKind.WorkflowSchedule;

    public Task RunTickAsync(CancellationToken cancellationToken = default)
        => service.TickAsync(cancellationToken);
}

internal sealed class WorkflowSchedulerBackgroundService(
    IWorkflowDefinitionStore definitionStore,
    WorkflowOrchestrationEngine engine,
    TimeProvider clock,
    ILogger<WorkflowSchedulerBackgroundService> logger) : BackgroundService
{
    // Counted per replica: at the 30-second tick a firing that keeps failing is given up after about five minutes.
    internal const int MaxFiringAttempts = 10;
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

    public IOpsNoticeSink? Notices { get; init; }

    // A replica that is killed while firing holds its claim this long; another replica then finishes the occurrence.
    internal static readonly TimeSpan ScheduleClaimRetention = TimeSpan.FromMinutes(5);

    // Compiled cron expressions, keyed by workflow id. Recomputed lazily when the
    // definition's cron expression changes.
    private readonly ConcurrentDictionary<string, CachedCron> _compiled = new(StringComparer.Ordinal);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OrchestrationLog.SchedulerBackgroundServiceStarted(logger);

        return PeriodicBackgroundLoop.RunAsync(
            new PeriodicBackgroundLoopOptions
            {
                Interval = TickInterval,
                ExecuteIterationAsync = TickAsync,
                OnIterationError = ex => OrchestrationLog.SchedulerTickFailed(logger, ex)
            },
            stoppingToken);
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        using var activity = Honua.ServiceDefaults.HonuaTelemetry.ActivitySource.StartActivity(
            OrchestrationTelemetry.Activities.SchedulerTick,
            System.Diagnostics.ActivityKind.Internal);

        var now = clock.GetUtcNow();
        var scheduled = await definitionStore.ListScheduledAsync(cancellationToken).ConfigureAwait(false);

        // Evict compiled-cron cache entries for workflow ids that no longer appear in the
        // scheduled list. Without this, a definition that is deleted and recreated with the
        // same id would inherit its predecessor's LastFireAt and skip early occurrences.
        EvictCompiledCacheForMissingWorkflows(scheduled);

        foreach (var definition in scheduled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (definition.Trigger is null || string.IsNullOrWhiteSpace(definition.Trigger.CronExpression))
            {
                continue;
            }

            var cached = _compiled.GetOrAdd(
                definition.WorkflowId,
                _ => CompileOrNull(definition));

            if (cached.Expression != definition.Trigger.CronExpression ||
                !string.Equals(cached.TimeZoneId, definition.Trigger.TimeZone ?? TimeZoneInfo.Utc.Id, StringComparison.Ordinal))
            {
                cached = CompileOrNull(definition);
                _compiled[definition.WorkflowId] = cached;
            }

            if (cached.Cron is null || cached.TimeZone is null)
            {
                if (!cached.InvalidLogged)
                {
                    OrchestrationLog.SchedulerDefinitionInvalid(
                        logger,
                        definition.WorkflowId,
                        cached.Expression,
                        cached.TimeZoneId);
                    _compiled[definition.WorkflowId] = cached with { InvalidLogged = true };
                }

                continue;
            }

            // Seed the in-memory cursor from the durable cursor on first encounter after a
            // restart so we never rewind into previously-fired occurrences. The per-firing
            // claim only survives ScheduleClaimRetention; the cursor is the long-lived
            // source of truth for replay protection.
            if (cached.LastFireAt is null)
            {
                var durableCursor = await definitionStore
                    .GetScheduleCursorAsync(definition.WorkflowId, cancellationToken)
                    .ConfigureAwait(false);
                var seeded = durableCursor ?? definition.UpdatedAt;
                cached = cached with { LastFireAt = seeded };
                _compiled[definition.WorkflowId] = cached;
            }

            if (cached.LastFireAt < definition.UpdatedAt)
            {
                cached = cached with { LastFireAt = definition.UpdatedAt };
                _compiled[definition.WorkflowId] = cached;
            }

            if (cached.PendingCursorAt is { } pendingCursor)
            {
                try
                {
                    await definitionStore
                        .AdvanceScheduleCursorAsync(definition.WorkflowId, pendingCursor, cancellationToken)
                        .ConfigureAwait(false);
                    cached = cached with { PendingCursorAt = null };
                    _compiled[definition.WorkflowId] = cached;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                // Intentional catch-all: advancing the durable cursor here is best-effort;
                // leaving PendingCursorAt set means the next tick will simply retry the advance.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    OrchestrationLog.SchedulerTickFailed(logger, ex);
                }
            }

            var lastFire = cached.LastFireAt ?? definition.UpdatedAt;
            var next = cached.Cron!.GetNextOccurrence(lastFire, cached.TimeZone!);
            if (next is null || next.Value > now)
            {
                continue;
            }

            // The claim keeps replicas from firing the same occurrence together. The occurrence's
            // run id is what keeps it to one run when a claim expires and it is fired again.
            var claimed = await definitionStore.TryClaimScheduleFireAsync(
                definition.WorkflowId,
                next.Value,
                ScheduleClaimRetention,
                cancellationToken).ConfigureAwait(false);

            if (!claimed)
            {
                var durableCursor = await definitionStore
                    .GetScheduleCursorAsync(definition.WorkflowId, cancellationToken)
                    .ConfigureAwait(false);
                if (durableCursor.HasValue && durableCursor.Value >= next.Value)
                {
                    _compiled[definition.WorkflowId] = cached with { LastFireAt = durableCursor.Value, FailedAttempts = 0 };
                }

                continue;
            }

            var durablePendingWritten = await FireClaimedOccurrenceAsync(
                new ClaimedFiring(definition, cached, next.Value),
                cancellationToken).ConfigureAwait(false);
            if (durablePendingWritten is null)
            {
                continue;
            }

            // Only advance the in-memory cursor when at least one durable write
            // (pending cursor or cursor advance) has succeeded. Without durable
            // protection a crash would lose the in-memory LastFireAt, allowing the
            // occurrence to replay after the claim TTL expires.
            var advanced = cached with
            {
                LastFireAt = durablePendingWritten.Value ? next : cached.LastFireAt,
                PendingCursorAt = next,
                FailedAttempts = 0
            };
            _compiled[definition.WorkflowId] = advanced;

            try
            {
                await definitionStore
                    .AdvanceScheduleCursorAsync(definition.WorkflowId, next.Value, cancellationToken)
                    .ConfigureAwait(false);
                _compiled[definition.WorkflowId] = advanced with { PendingCursorAt = null, LastFireAt = next };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // Intentional catch-all: advancing the durable cursor here is best-effort; the
            // in-memory cursor already moved above, and a failed durable advance is retried
            // (or reconciled from PendingCursorAt) on a later tick.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                OrchestrationLog.SchedulerTickFailed(logger, ex);
            }
        }
    }

    // The durable cursor moves past the occurrence only once it has a run: the started run, or a Failed
    // run recording the refusal. Returns null when the claim is released for a later tick; otherwise
    // whether the pending durable cursor was written.
    private async Task<bool?> FireClaimedOccurrenceAsync(ClaimedFiring firing, CancellationToken cancellationToken)
    {
        var (definition, _, fireTime) = firing;
        string? refusal = null;
        try
        {
            await engine.CreateRunOnceAsync(definition, FiringRequest(firing), cancellationToken).ConfigureAwait(false);
            OrchestrationLog.SchedulerTriggered(logger, definition.WorkflowId, fireTime);
        }
        catch (Exception ex) when (ex is WorkflowDefinitionValidationException or GeoprocessingValidationException)
        {
            refusal = ex.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryReleaseScheduleClaimAsync(definition.WorkflowId, fireTime).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            refusal = await ReleaseForRetryAsync(firing, ex).ConfigureAwait(false);
            if (refusal is null)
            {
                return null;
            }
        }

        if (refusal is not null && !await RecordRefusalAsync(firing, refusal, cancellationToken).ConfigureAwait(false))
        {
            await TryReleaseScheduleClaimAsync(definition.WorkflowId, fireTime).ConfigureAwait(false);
            return null;
        }

        return await TryWritePendingCursorAsync(definition.WorkflowId, fireTime, cancellationToken).ConfigureAwait(false);
    }

    // Returns the refusal reason once the occurrence has used up its attempts.
    private async Task<string?> ReleaseForRetryAsync(ClaimedFiring firing, Exception failure)
    {
        var (definition, cached, fireTime) = firing;
        var attempts = cached.FailedAttempts + 1;
        OrchestrationLog.SchedulerFiringFailed(logger, definition.WorkflowId, fireTime, attempts, failure);
        if (attempts >= MaxFiringAttempts)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"The scheduled firing could not start after {MaxFiringAttempts} attempts; the server log for workflow '{definition.WorkflowId}' has each failure.");
        }

        _compiled[definition.WorkflowId] = cached with { FailedAttempts = attempts };
        await TryReleaseScheduleClaimAsync(definition.WorkflowId, fireTime).ConfigureAwait(false);
        return null;
    }

    private async Task<bool> RecordRefusalAsync(ClaimedFiring firing, string reason, CancellationToken cancellationToken)
    {
        var (definition, _, fireTime) = firing;
        OrchestrationLog.SchedulerFiringRefused(logger, definition.WorkflowId, fireTime, reason);
        try
        {
            await engine.RecordRefusedFiringAsync(
                definition,
                new RefusedFiring(FiringRunId(definition.WorkflowId, fireTime), reason, FiringMetadata(fireTime)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            OrchestrationLog.SchedulerTickFailed(logger, ex);
            return false;
        }

        if (Notices is not null)
        {
            try
            {
                await Notices.RaiseAsync(RefusedFiringNotice(definition, fireTime, reason), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                OrchestrationLog.SchedulerTickFailed(logger, ex);
            }
        }

        return true;
    }

    // One id per occurrence, so an occurrence fired or refused again after a lost cursor write stays a single run.
    internal static string FiringRunId(string workflowId, DateTimeOffset fireTime)
    {
        var occurrence = string.Create(CultureInfo.InvariantCulture, $"{workflowId}|{fireTime.UtcDateTime:O}");
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(occurrence));
        return $"wf-{Convert.ToHexStringLower(digest.AsSpan(0, 16))}";
    }

    internal static OpsNotice RefusedFiringNotice(WorkflowDefinition definition, DateTimeOffset fireTime, string reason)
    {
        var firedAt = fireTime.ToString("O", CultureInfo.InvariantCulture);
        return new OpsNotice
        {
            Source = "workflow-schedule",
            Severity = AlertSeverity.Warning,
            Title = $"Scheduled workflow '{definition.Name}' did not run",
            Body = $"The firing of '{definition.Name}' due at {firedAt} was refused: {reason}",
            WhatToDo = "Open the workflow's failed run for the reason. If its author lost access or left, republish the workflow as someone who holds the roles it needs; later firings are refused the same way until then.",
            DedupeIdentifier = $"{definition.WorkflowId}:{firedAt}",
            Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["workflowId"] = definition.WorkflowId,
                ["fireTime"] = firedAt,
            },
        };
    }

    private static WorkflowRunRequest FiringRequest(ClaimedFiring firing)
        => new()
        {
            RunId = FiringRunId(firing.Definition.WorkflowId, firing.FireTime),
            TriggerKind = WorkflowTriggerKind.Cron,
            Principal = OrchestrationSystemPrincipal.Create(null),
            Metadata = FiringMetadata(firing.FireTime)
        };

    private static Dictionary<string, string> FiringMetadata(DateTimeOffset fireTime)
        => new(StringComparer.Ordinal)
        {
            ["scheduler.fire_time"] = fireTime.ToString("O", CultureInfo.InvariantCulture)
        };

    // Best effort: a failed write leaves the cursor advance to be retried or reconciled on a later tick.
    private async Task<bool> TryWritePendingCursorAsync(string workflowId, DateTimeOffset fireTime, CancellationToken cancellationToken)
    {
        try
        {
            await definitionStore
                .SetPendingScheduleCursorAsync(workflowId, fireTime, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OrchestrationLog.SchedulerTickFailed(logger, ex);
            return false;
        }
    }

    private void EvictCompiledCacheForMissingWorkflows(IReadOnlyList<WorkflowDefinition> scheduled)
    {
        if (_compiled.IsEmpty)
        {
            return;
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in scheduled)
        {
            present.Add(definition.WorkflowId);
        }

        foreach (var cachedId in _compiled.Keys.Where(cachedId => !present.Contains(cachedId)))
        {
            _compiled.TryRemove(cachedId, out _);
        }
    }

    private async Task TryReleaseScheduleClaimAsync(string workflowId, DateTimeOffset fireTime)
    {
        try
        {
            await definitionStore
                .ReleaseScheduleClaimAsync(workflowId, fireTime, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // If release fails, the claim TTL still bounds the worst case: the slot stays
            // reserved until the retention expires. Log but do not surface the failure.
            OrchestrationLog.SchedulerTickFailed(logger, ex);
        }
    }

    private static CachedCron CompileOrNull(WorkflowDefinition definition)
    {
        // Callers only invoke this after confirming Trigger/CronExpression are present, but guard
        // explicitly here too so the method is correct on its own rather than relying on a blind
        // null-forgiving operator against an external invariant.
        if (definition.Trigger is null || string.IsNullOrWhiteSpace(definition.Trigger.CronExpression))
        {
            return new CachedCron(
                definition.Trigger?.CronExpression ?? string.Empty,
                definition.Trigger?.TimeZone ?? TimeZoneInfo.Utc.Id,
                null,
                null,
                null,
                false,
                null);
        }

        // Trigger and its CronExpression are guaranteed non-null/non-whitespace past the guard
        // above, so no null-conditional/coalescing is needed for them below.
        try
        {
            var expression = definition.Trigger.CronExpression;
            var timeZoneId = definition.Trigger.TimeZone ?? TimeZoneInfo.Utc.Id;
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            var cron = CronExpression.Parse(expression);
            return new CachedCron(expression, timeZoneId, cron, timeZone, null, false, null);
        }
        // Intentional catch-all: TimeZoneInfo.FindSystemTimeZoneById and CronExpression.Parse
        // can throw several distinct exception types (invalid id, invalid expression, platform
        // ICU/timezone-db lookup failures); any of them means the schedule is unusable and
        // must fall back to the invalid-cron sentinel below rather than crash the tick loop.
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Not logged here: this is a static helper with no logger access. The caller
            // (TickAsync) detects the resulting Cron/TimeZone == null and logs it exactly
            // once per definition via OrchestrationLog.SchedulerDefinitionInvalid, tracked
            // by CachedCron.InvalidLogged so a persistently-invalid cron expression doesn't
            // spam the log on every tick.
            return new CachedCron(
                definition.Trigger.CronExpression,
                definition.Trigger.TimeZone ?? TimeZoneInfo.Utc.Id,
                null,
                null,
                null,
                false,
                null);
        }
    }

    private sealed record CachedCron(
        string Expression,
        string TimeZoneId,
        CronExpression? Cron,
        TimeZoneInfo? TimeZone,
        DateTimeOffset? LastFireAt,
        bool InvalidLogged,
        DateTimeOffset? PendingCursorAt)
    {
        public int FailedAttempts { get; init; }
    }

    private readonly record struct ClaimedFiring(
        WorkflowDefinition Definition,
        CachedCron Cached,
        DateTimeOffset FireTime);
}
