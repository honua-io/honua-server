// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.ControlPlane;
using Honua.Geoprocessing.Diagnostics;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Monitoring;

internal sealed class LocalOperateEventFeed : IOperateEventFeed
{
    internal const int MaxPageSize = 200;
    internal const string ReleaseCoverage =
        "release events cover only this server process since it started; read the deploy operations for release history";
    internal const string UnreadPages =
        "the read stopped before it had checked every stored event; narrow the filters or the time range";
    internal const string UnreadableProgress = "the progress of some jobs could not be read";
    private const int MaxSourceScanPages = 4;
    private const int DurableJobScanPageSize = 50;
    private static readonly ExecutionJobStatus[] NoticeExecutionJobStatuses =
    [
        ExecutionJobStatus.Succeeded,
        ExecutionJobStatus.Failed,
        ExecutionJobStatus.Cancelled
    ];
    private static readonly ExecutionJobStatus[] WarningExecutionJobStatuses =
    [
        ExecutionJobStatus.Failed,
        ExecutionJobStatus.Cancelled
    ];
    private static readonly ExecutionJobStatus[] ErrorExecutionJobStatuses =
    [
        ExecutionJobStatus.Failed
    ];

    private readonly IAlertEventQuery? _alertQuery;
    private readonly IAuditLogReader? _auditReader;
    private readonly IUniversalProgressStore? _progressStore;
    private readonly IExecutionJobStore? _jobStore;
    private readonly ReleaseTimelineBuffer? _releaseTimeline;
    private readonly ILogger<LocalOperateEventFeed> _logger;

    public LocalOperateEventFeed(
        ILogger<LocalOperateEventFeed> logger,
        IAlertEventQuery? alertQuery = null,
        IAuditLogReader? auditReader = null,
        IUniversalProgressStore? progressStore = null,
        IExecutionJobStore? jobStore = null,
        ReleaseTimelineBuffer? releaseTimeline = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _alertQuery = alertQuery;
        _auditReader = auditReader;
        _progressStore = progressStore;
        _jobStore = jobStore;
        _releaseTimeline = releaseTimeline;
    }

    public async Task<OperateEventPage> ListAsync(OperateEventFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var (sourceFilter, cursor) = OperateEventCursor.ParseSourceFilter(filter);
        var pageSize = Math.Min(MaxPageSize, Math.Max(1, filter.PageSize));
        var requestedKinds = filter.Kinds is { Count: > 0 } ? new HashSet<OperateEventKind>(filter.Kinds) : null;
        bool Wanted(OperateEventKind kind) => requestedKinds is null || requestedKinds.Contains(kind);

        var collected = new List<OperateEvent>();
        Dictionary<OperateEventKind, string>? sourceErrors = null;
        var partial = false;

        // Each upstream source is read with the same bounded page size, so a source that fills its
        // bound may be hiding older matches even before the post-merge trim discards anything.
        var sourceTruncated = false;
        void ReportGap(OperateEventKind kind, string reason)
        {
            partial = true;
            sourceErrors ??= new();
            sourceErrors[kind] = reason;
        }

        void Collect(OperateEventKind kind, SourceRead read)
        {
            sourceTruncated |= read.HasUnreadPages || read.Items.Count >= pageSize;
            collected.AddRange(read.Items);
            if (read.DescribeGap() is { } gap)
            {
                ReportGap(kind, gap);
            }
        }

        var request = new OperateEventReadRequest
        {
            Filter = sourceFilter,
            Cursor = cursor,
            PageSize = pageSize,
        };
        var alertTask = Wanted(OperateEventKind.Alert) && _alertQuery is not null
            ? LoadAlertsAsync(request, cancellationToken)
            : Task.FromResult(SourceRead.Empty);

        var auditTask = Wanted(OperateEventKind.Audit) && _auditReader is not null
            ? LoadAuditAsync(request, cancellationToken)
            : Task.FromResult(SourceRead.Empty);

        var jobTask = Wanted(OperateEventKind.Job) && (_progressStore is not null || _jobStore is not null)
            ? LoadJobsAsync(request, cancellationToken)
            : Task.FromResult(SourceRead.Empty);

        var releaseTask = Wanted(OperateEventKind.Release) && _releaseTimeline is not null && ReleaseSourceCanMatch(sourceFilter)
            ? LoadReleasesAsync(request)
            : Task.FromResult(SourceRead.Empty);

        try
        {
            Collect(OperateEventKind.Alert, await alertTask.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportGap(OperateEventKind.Alert, "alert source unavailable");
            ObservabilityFeedLog.AlertSourceFailed(_logger, ex);
        }

        try
        {
            Collect(OperateEventKind.Audit, await auditTask.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportGap(OperateEventKind.Audit, "audit source unavailable");
            ObservabilityFeedLog.AuditSourceFailed(_logger, ex);
        }

        try
        {
            Collect(OperateEventKind.Job, await jobTask.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportGap(OperateEventKind.Job, "job source unavailable");
            ObservabilityFeedLog.JobSourceFailed(_logger, ex);
        }

        try
        {
            Collect(OperateEventKind.Release, await releaseTask.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportGap(OperateEventKind.Release, "release source unavailable");
            ObservabilityFeedLog.ReleaseSourceFailed(_logger, ex);
        }

        // Release events are held in this server process only, so an empty list is not proof that none happened.
        if (_releaseTimeline is null
            ? requestedKinds?.Contains(OperateEventKind.Release) == true
            : Wanted(OperateEventKind.Release) && ReleaseSourceCanMatch(filter))
        {
            partial = true;
            sourceErrors ??= new();
            sourceErrors.TryAdd(OperateEventKind.Release, ReleaseCoverage);
        }

        if (requestedKinds?.Contains(OperateEventKind.Incident) == true)
        {
            ReportGap(OperateEventKind.Incident, "incident events are not in this timeline; read the incident context");
        }

        collected.RemoveAll(item => !MatchesFilter(filter, item, matchResourceRef: false)
            || (cursor is not null && !cursor.ShouldInclude(item)));
        return OperateEventCursor.FinalizePage(new OperateEventPageDraft
        {
            Collected = collected,
            Filter = filter,
            Cursor = cursor,
            PageSize = pageSize,
            Partial = partial,
            SourceTruncated = sourceTruncated,
            SourceErrors = sourceErrors,
        });
    }

    private async Task<SourceRead> LoadAlertsAsync(
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        var filter = request.Filter;
        var eventCursor = request.Cursor;
        var pageSize = request.PageSize;
        Debug.Assert(_alertQuery is not null);

        if (!AlertSourceCanMatch(filter))
        {
            return SourceRead.Empty;
        }

        if (!string.IsNullOrWhiteSpace(filter.ResourceRef))
        {
            if (!TryParseAlertResourceRef(filter.ResourceRef, out var eventId))
            {
                return SourceRead.Empty;
            }

            var item = await _alertQuery!.GetAsync(eventId, cancellationToken).ConfigureAwait(false);
            if (item is null)
            {
                return SourceRead.Empty;
            }

            var value = MapAlertEvent(item);
            return MatchesFilter(filter, value) ? new SourceRead([value]) : SourceRead.Empty;
        }

        var alertFilter = new AlertEventFilter
        {
            From = filter.From,
            To = filter.To,
            ServiceId = filter.ServiceId,
            LayerId = filter.LayerId,
            Severities = ToAlertSeverities(filter.MinimumSeverity),
            PageSize = pageSize
        };

        return await ScanPagesAsync(pageSize, async cursor =>
        {
            var page = await _alertQuery!.ListAsync(alertFilter with { Cursor = cursor }, cancellationToken).ConfigureAwait(false);
            return new(page.Items.Select(MapAlertEvent).Where(value => MatchesFilter(filter, value) && (eventCursor is null || eventCursor.ShouldInclude(value))).ToArray(), page.NextCursor);
        }).ConfigureAwait(false);
    }

    private async Task<SourceRead> LoadAuditAsync(
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        var filter = request.Filter;
        var eventCursor = request.Cursor;
        var pageSize = request.PageSize;
        Debug.Assert(_auditReader is not null);

        if (!AuditSourceCanMatch(filter))
        {
            return SourceRead.Empty;
        }

        var outcomes = ToAuditOutcomes(filter.MinimumSeverity);
        if (outcomes is { Length: 0 })
        {
            return SourceRead.Empty;
        }

        var resourceFilter = ParseAuditResourceRef(filter.ResourceRef);
        if (!string.IsNullOrWhiteSpace(filter.ResourceRef) && resourceFilter is null)
        {
            return SourceRead.Empty;
        }

        var auditFilter = new AuditLogFilter
        {
            From = filter.From,
            To = filter.To,
            Actor = filter.Actor,
            ResourceType = resourceFilter?.ResourceType,
            ResourceId = resourceFilter?.ResourceId,
            Outcomes = outcomes,
            CorrelationId = filter.CorrelationId,
            PageSize = pageSize
        };

        return await ScanPagesAsync(pageSize, async cursor =>
        {
            var page = await _auditReader!.ListAsync(auditFilter with { Cursor = cursor }, cancellationToken).ConfigureAwait(false);
            var matches = page.Items.Select(MapAuditRecord)
                .Where(value => MatchesFilter(filter, value, matchResourceRef: false)
                    && MatchesAuditResourceFilter(resourceFilter, value.ResourceRef)
                    && (eventCursor is null || eventCursor.ShouldInclude(value)));
            return new(matches.ToArray(), page.NextCursor);
        }).ConfigureAwait(false);
    }

    private static async Task<SourceRead> ScanPagesAsync(int pageSize, Func<string?, Task<SourcePage>> readPageAsync)
    {
        var results = new List<OperateEvent>(pageSize);
        string? cursor = null;
        for (var scanPage = 0; scanPage < MaxSourceScanPages; scanPage++)
        {
            var page = await readPageAsync(cursor).ConfigureAwait(false);
            results.AddRange(page.Matches.Take(pageSize - results.Count));
            if (results.Count == pageSize || string.IsNullOrEmpty(page.NextCursor))
            {
                return new(results);
            }

            if (string.Equals(page.NextCursor, cursor, StringComparison.Ordinal))
            {
                break;
            }

            cursor = page.NextCursor;
        }

        return new(results) { HasUnreadPages = true };
    }

    private static bool MatchesAuditResourceFilter(
        AuditResourceFilter? filter,
        string? resourceRef)
    {
        if (filter is null)
        {
            return true;
        }

        if (filter.ResourceId is not null)
        {
            return string.Equals(
                resourceRef,
                $"{filter.ResourceType}/{filter.ResourceId}",
                StringComparison.Ordinal);
        }

        return string.Equals(resourceRef, filter.ResourceType, StringComparison.Ordinal) ||
            (resourceRef?.StartsWith(filter.ResourceType + "/", StringComparison.Ordinal) ?? false);
    }

    private async Task<SourceRead> LoadJobsAsync(
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        var filter = request.Filter;
        var pageSize = request.PageSize;
        if (TryGetDirectJobLookup(filter, out var operationId))
        {
            return await LoadSingleJobAsync(filter, operationId, cancellationToken).ConfigureAwait(false);
        }

        var results = new List<OperateEvent>(pageSize * 2);
        var seenOperationIds = new HashSet<string>(StringComparer.Ordinal);
        var seenEventIds = new HashSet<string>(StringComparer.Ordinal);

        var durable = _jobStore is null
            ? SourceRead.Empty
            : await LoadDurableJobsAsync(request, cancellationToken).ConfigureAwait(false);
        AddUniqueJobEvents(results, durable.Items, seenOperationIds, seenEventIds);

        var progress = _progressStore is null
            ? SourceRead.Empty
            : await LoadProgressJobsAsync(request, cancellationToken).ConfigureAwait(false);
        AddUniqueJobEvents(results, progress.Items, seenOperationIds, seenEventIds);

        return progress with { Items = NewestFirst(results, pageSize), HasUnreadPages = durable.HasUnreadPages };
    }

    private static List<OperateEvent> NewestFirst(List<OperateEvent> events, int pageSize)
    {
        events.Sort(static (left, right) => right.OccurredAt.CompareTo(left.OccurredAt));
        return events.Count <= pageSize ? events : events.GetRange(0, pageSize);
    }

    private Task<SourceRead> LoadReleasesAsync(OperateEventReadRequest request)
    {
        var filter = request.Filter;
        var eventCursor = request.Cursor;
        var pageSize = request.PageSize;
        Debug.Assert(_releaseTimeline is not null);

        var results = new List<OperateEvent>(pageSize);
        foreach (var value in _releaseTimeline!.Snapshot())
        {
            if (!MatchesFilter(filter, value) || (eventCursor is not null && !eventCursor.ShouldInclude(value)))
            {
                continue;
            }

            results.Add(value);
            if (results.Count == pageSize)
            {
                break;
            }
        }

        return Task.FromResult(new SourceRead(results));
    }

    private async Task<SourceRead> LoadProgressJobsAsync(
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        Debug.Assert(_progressStore is not null);
        if (!ProgressJobSourceCanMatch(request.Filter) || !string.IsNullOrWhiteSpace(request.Filter.ResourceRef))
        {
            return SourceRead.Empty;
        }

        var ids = await _progressStore!.GetActiveOperationIdsAsync(operationType: null, cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return SourceRead.Empty;
        }

        // GetActiveOperationIdsAsync returns IDs in undefined order; load and order everything before truncating.
        var mapped = new List<OperateEvent>(ids.Count);
        var hasUnreadableProgress = false;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (item, unreadable) = await TryReadProgressEventAsync(id, request, cancellationToken).ConfigureAwait(false);
            hasUnreadableProgress |= unreadable;
            if (item is not null)
            {
                mapped.Add(item);
            }
        }

        return new(NewestFirst(mapped, request.PageSize)) { HasUnreadableProgress = hasUnreadableProgress };
    }

    private async Task<(OperateEvent? Item, bool Unreadable)> TryReadProgressEventAsync(
        string id,
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        IOperationProgress? progress;
        try
        {
            progress = await _progressStore!.GetProgressAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ObservabilityFeedLog.ProgressFetchFailed(_logger, id, ex);
            return (null, true);
        }

        if (progress is null)
        {
            return (null, false);
        }

        var value = MapProgress(progress);
        var included = MatchesFilter(request.Filter, value)
            && (request.Cursor is null || request.Cursor.ShouldInclude(value));
        return (included ? value : null, false);
    }

    private async Task<SourceRead> LoadSingleJobAsync(
        OperateEventFilter filter,
        string operationId,
        CancellationToken cancellationToken)
    {
        if (_jobStore is not null)
        {
            var job = await _jobStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (job is not null)
            {
                var durable = MapExecutionJob(job);
                return MatchesDurableJobFilter(filter, job, durable) ? new SourceRead([durable]) : SourceRead.Empty;
            }
        }

        return _progressStore is null
            ? SourceRead.Empty
            : await LoadSingleProgressJobAsync(filter, operationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SourceRead> LoadSingleProgressJobAsync(
        OperateEventFilter filter,
        string operationId,
        CancellationToken cancellationToken)
    {
        Debug.Assert(_progressStore is not null);

        IOperationProgress? progress;
        try
        {
            progress = await _progressStore!.GetProgressAsync(operationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ObservabilityFeedLog.ProgressFetchFailed(_logger, operationId, ex);
            return SourceRead.Empty with { HasUnreadableProgress = true };
        }

        if (progress is null)
        {
            return SourceRead.Empty;
        }

        var value = MapProgress(progress);
        if (!MatchesFilter(filter, value))
        {
            return SourceRead.Empty;
        }

        return new([value]);
    }

    private async Task<SourceRead> LoadDurableJobsAsync(
        OperateEventReadRequest request,
        CancellationToken cancellationToken)
    {
        var filter = request.Filter;
        var eventCursor = request.Cursor;
        var pageSize = request.PageSize;
        Debug.Assert(_jobStore is not null);

        if (!DurableJobSourceCanMatch(filter))
        {
            return SourceRead.Empty;
        }

        var scanLimit = Math.Min(MaxPageSize, Math.Max(pageSize, DurableJobScanPageSize));
        var statuses = ToExecutionJobStatuses(filter.MinimumSeverity);
        return await ScanPagesAsync(pageSize, async cursor =>
        {
            var page = await _jobStore.QueryAsync(
                    new ExecutionJobQuery
                    {
                        Statuses = statuses,
                        RequestedBy = filter.Actor,
                        CorrelationId = filter.CorrelationId,
                        TraceId = filter.TraceId,
                        ResourceRef = filter.ResourceRef,
                        ReleaseId = filter.ReleaseId,
                        ChangeSetId = filter.ChangeSetId,
                        // Lower time bounds are event-time filters because durable
                        // job events emit UpdatedAt/CompletedAt, not CreatedAt.
                        // CreatedTo is still safe: a job cannot emit before creation.
                        UpdatedFrom = filter.From,
                        CreatedTo = filter.To,
                        Cursor = cursor,
                        Limit = scanLimit
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var matches = page.Items
                .Select(job => (Job: job, Event: MapExecutionJob(job)))
                .Where(item => MatchesDurableJobFilter(filter, item.Job, item.Event)
                    && (eventCursor is null || eventCursor.ShouldInclude(item.Event)))
                .Select(item => item.Event);
            return new(matches.ToArray(), page.NextCursor);
        }).ConfigureAwait(false);
    }

    private static bool MatchesFilter(OperateEventFilter filter, OperateEvent value, bool matchResourceRef = true)
    {
        if (filter.From is { } fromBound && value.OccurredAt < fromBound)
        {
            return false;
        }

        if (filter.To is { } toBound && value.OccurredAt >= toBound)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ServiceId) &&
            !string.Equals(value.ServiceId, filter.ServiceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filter.LayerId is { } layerId && value.LayerId != layerId)
        {
            return false;
        }

        if (filter.MinimumSeverity is { } min && value.Severity < min)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.CorrelationId) &&
            !string.Equals(value.CorrelationId, filter.CorrelationId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.TraceId) &&
            !string.Equals(value.TraceId, filter.TraceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.RequestId) &&
            !string.Equals(value.RequestId, filter.RequestId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.OperationId) &&
            !string.Equals(value.OperationId, filter.OperationId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ReleaseId) &&
            !string.Equals(value.ReleaseId, filter.ReleaseId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ChangeSetId) &&
            !string.Equals(value.ChangeSetId, filter.ChangeSetId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.Actor) &&
            !string.Equals(value.Actor, filter.Actor, StringComparison.Ordinal))
        {
            return false;
        }

        if (matchResourceRef &&
            !string.IsNullOrWhiteSpace(filter.ResourceRef) &&
            !string.Equals(value.ResourceRef, filter.ResourceRef, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesDurableJobFilter(
        OperateEventFilter filter,
        ExecutionJobRecord job,
        OperateEvent value)
    {
        if (!MatchesFilter(filter, value, matchResourceRef: false))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(filter.ResourceRef) ||
            string.Equals(value.ResourceRef, filter.ResourceRef, StringComparison.Ordinal))
        {
            return true;
        }

        return GetResourceRefs(job).Contains(filter.ResourceRef, StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryGetDirectJobLookup(OperateEventFilter filter, out string operationId)
    {
        if (!string.IsNullOrWhiteSpace(filter.ResourceRef) &&
            TryParseJobResourceRef(filter.ResourceRef, out operationId))
        {
            return true;
        }

        operationId = filter.OperationId ?? string.Empty;
        return !string.IsNullOrWhiteSpace(operationId);
    }

    private static void AddUniqueJobEvents(
        List<OperateEvent> target,
        IReadOnlyList<OperateEvent> source,
        HashSet<string> seenOperationIds,
        HashSet<string> seenEventIds)
    {
        foreach (var item in source)
        {
            if (!string.IsNullOrWhiteSpace(item.OperationId))
            {
                if (!seenOperationIds.Add(item.OperationId))
                {
                    continue;
                }
            }
            else if (!seenEventIds.Add(item.EventId))
            {
                continue;
            }

            target.Add(item);
        }
    }

    private static bool AlertSourceCanMatch(OperateEventFilter filter)
        => string.IsNullOrWhiteSpace(filter.CorrelationId) &&
           string.IsNullOrWhiteSpace(filter.TraceId) &&
           string.IsNullOrWhiteSpace(filter.RequestId) &&
           string.IsNullOrWhiteSpace(filter.OperationId) &&
           string.IsNullOrWhiteSpace(filter.ReleaseId) &&
           string.IsNullOrWhiteSpace(filter.ChangeSetId) &&
           string.IsNullOrWhiteSpace(filter.Actor);

    private static bool AuditSourceCanMatch(OperateEventFilter filter)
        => string.IsNullOrWhiteSpace(filter.ServiceId) &&
           filter.LayerId is null &&
           string.IsNullOrWhiteSpace(filter.TraceId) &&
           string.IsNullOrWhiteSpace(filter.RequestId) &&
           string.IsNullOrWhiteSpace(filter.OperationId) &&
           string.IsNullOrWhiteSpace(filter.ReleaseId) &&
           string.IsNullOrWhiteSpace(filter.ChangeSetId);

    private static bool DurableJobSourceCanMatch(OperateEventFilter filter)
        => string.IsNullOrWhiteSpace(filter.ServiceId) &&
           filter.LayerId is null &&
           string.IsNullOrWhiteSpace(filter.RequestId) &&
           filter.MinimumSeverity != OperateEventSeverity.Critical;

    private static bool ReleaseSourceCanMatch(OperateEventFilter filter)
        => string.IsNullOrWhiteSpace(filter.ServiceId) &&
           filter.LayerId is null &&
           string.IsNullOrWhiteSpace(filter.TraceId) &&
           string.IsNullOrWhiteSpace(filter.RequestId) &&
           string.IsNullOrWhiteSpace(filter.ChangeSetId);

    private static bool ProgressJobSourceCanMatch(OperateEventFilter filter)
        => string.IsNullOrWhiteSpace(filter.ServiceId) &&
           filter.LayerId is null &&
           string.IsNullOrWhiteSpace(filter.CorrelationId) &&
           string.IsNullOrWhiteSpace(filter.TraceId) &&
           string.IsNullOrWhiteSpace(filter.RequestId) &&
           string.IsNullOrWhiteSpace(filter.ReleaseId) &&
           string.IsNullOrWhiteSpace(filter.ChangeSetId) &&
           string.IsNullOrWhiteSpace(filter.Actor) &&
           filter.MinimumSeverity != OperateEventSeverity.Critical;

    private static AlertSeverity[]? ToAlertSeverities(OperateEventSeverity? minimumSeverity)
        => minimumSeverity switch
        {
            null or OperateEventSeverity.Info => null,
            OperateEventSeverity.Notice or OperateEventSeverity.Warning => new[] { AlertSeverity.Warning, AlertSeverity.Critical },
            OperateEventSeverity.Error or OperateEventSeverity.Critical => new[] { AlertSeverity.Critical },
            _ => null
        };

    private static AuditOutcome[]? ToAuditOutcomes(OperateEventSeverity? minimumSeverity)
        => minimumSeverity switch
        {
            null or OperateEventSeverity.Info or OperateEventSeverity.Notice => null,
            OperateEventSeverity.Warning => new[] { AuditOutcome.Failure, AuditOutcome.Denied },
            OperateEventSeverity.Error => new[] { AuditOutcome.Failure },
            OperateEventSeverity.Critical => Array.Empty<AuditOutcome>(),
            _ => null
        };

    private static ExecutionJobStatus[] ToExecutionJobStatuses(OperateEventSeverity? minimumSeverity)
        => minimumSeverity switch
        {
            null or OperateEventSeverity.Info => Array.Empty<ExecutionJobStatus>(),
            OperateEventSeverity.Notice => NoticeExecutionJobStatuses,
            OperateEventSeverity.Warning => WarningExecutionJobStatuses,
            OperateEventSeverity.Error => ErrorExecutionJobStatuses,
            _ => Array.Empty<ExecutionJobStatus>()
        };

    private static bool TryParseAlertResourceRef(string resourceRef, out long eventId)
    {
        const string Prefix = "alert/";
        eventId = 0;
        return resourceRef.StartsWith(Prefix, StringComparison.Ordinal) &&
               long.TryParse(resourceRef[Prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out eventId);
    }

    private static bool TryParseJobResourceRef(string resourceRef, out string operationId)
    {
        const string Prefix = "job/";
        operationId = string.Empty;
        if (!resourceRef.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        operationId = resourceRef[Prefix.Length..];
        return !string.IsNullOrWhiteSpace(operationId);
    }

    private static AuditResourceFilter? ParseAuditResourceRef(string? resourceRef)
    {
        if (string.IsNullOrWhiteSpace(resourceRef))
        {
            return null;
        }

        var slash = resourceRef.IndexOf('/');
        if (slash < 0)
        {
            return new AuditResourceFilter(resourceRef, ResourceId: null);
        }

        if (slash == 0 || slash == resourceRef.Length - 1)
        {
            return null;
        }

        return new AuditResourceFilter(resourceRef[..slash], resourceRef[(slash + 1)..]);
    }

    private static OperateEvent MapAlertEvent(AlertEventSummary summary)
    {
        var details = ObservabilityAlertEventResponseMapper.Map(summary);
        return new OperateEvent
        {
            EventId = "alert:" + summary.EventId.ToString(CultureInfo.InvariantCulture),
            Kind = OperateEventKind.Alert,
            Severity = MapAlertSeverity(summary.Severity),
            OccurredAt = summary.OccurredAt,
            Title = details.Title ?? string.Create(CultureInfo.InvariantCulture, $"{summary.TriggerType} alert on layer {summary.LayerId}"),
            Summary = details.Body ?? summary.RuleName,
            ServiceId = summary.ServiceId,
            LayerId = summary.LayerId,
            ObjectId = summary.ObjectId,
            ResourceRef = details.ResourceRef,
            DetailsJson = JsonSerializer.Serialize(details, ObservabilityJsonContext.Default.ObservabilityAlertEventResponse)
        };
    }

    private static OperateEvent MapAuditRecord(AuditEventRecord record)
    {
        var ref_ = string.IsNullOrEmpty(record.ResourceId)
            ? record.ResourceType
            : $"{record.ResourceType}/{record.ResourceId}";

        return new OperateEvent
        {
            EventId = "audit:" + record.AuditId.ToString(CultureInfo.InvariantCulture),
            Kind = OperateEventKind.Audit,
            Severity = MapAuditSeverity(record.Outcome),
            OccurredAt = record.Timestamp,
            Title = record.Action,
            Summary = $"{record.EventType} by {record.Actor}",
            Actor = record.Actor,
            CorrelationId = record.CorrelationId,
            ResourceRef = ref_,
            DetailsJson = AuditDetailsProjection.Project(record),
        };
    }

    private static OperateEvent MapProgress(IOperationProgress progress)
    {
        return new OperateEvent
        {
            EventId = "job:" + progress.OperationId,
            Kind = OperateEventKind.Job,
            Severity = MapJobSeverity(progress.Status),
            OccurredAt = progress.CompletedAt ?? progress.StartedAt,
            Title = $"{progress.Type} {progress.Status}",
            Summary = DescribeOutcome(progress.ErrorMessage, progress.CurrentPhase),
            OperationId = progress.OperationId,
            ResourceRef = "job/" + progress.OperationId
        };
    }

    private static string? DescribeOutcome(string? error, string? phase)
        => string.IsNullOrWhiteSpace(error) ? phase : GpDiagnosticRedactor.RedactProse(error, GpDiagnosticRedactor.ListedMessageLength);

    private static OperateEvent MapExecutionJob(ExecutionJobRecord job)
    {
        return new OperateEvent
        {
            EventId = "job:" + job.OperationId,
            Kind = OperateEventKind.Job,
            Severity = MapExecutionJobSeverity(job.Status),
            OccurredAt = job.CompletedAt ?? job.UpdatedAt,
            Title = $"{job.Spec.Kind} {job.Status}",
            Summary = DescribeOutcome(job.ErrorMessage, job.CurrentPhase),
            Actor = job.Audit.RequestedBy,
            CorrelationId = job.Audit.CorrelationId,
            TraceId = GetParameter(job, ExecutionJobParameterKeys.TraceId),
            OperationId = job.OperationId,
            ReleaseId = GetParameter(job, ExecutionJobParameterKeys.ReleaseId),
            ChangeSetId = GetParameter(job, ExecutionJobParameterKeys.ChangeSetId),
            ResourceRef = "job/" + job.OperationId
        };
    }

    private static OperateEventSeverity MapAlertSeverity(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Info => OperateEventSeverity.Info,
        AlertSeverity.Warning => OperateEventSeverity.Warning,
        AlertSeverity.Critical => OperateEventSeverity.Critical,
        _ => OperateEventSeverity.Notice
    };

    private static OperateEventSeverity MapAuditSeverity(AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => OperateEventSeverity.Notice,
        AuditOutcome.Failure => OperateEventSeverity.Error,
        AuditOutcome.Denied => OperateEventSeverity.Warning,
        _ => OperateEventSeverity.Info
    };

    private static OperateEventSeverity MapJobSeverity(OperationStatus status) => status switch
    {
        OperationStatus.Failed => OperateEventSeverity.Error,
        OperationStatus.Cancelled => OperateEventSeverity.Warning,
        OperationStatus.Completed => OperateEventSeverity.Notice,
        _ => OperateEventSeverity.Info
    };

    private static OperateEventSeverity MapExecutionJobSeverity(ExecutionJobStatus status) => status switch
    {
        ExecutionJobStatus.Failed => OperateEventSeverity.Error,
        ExecutionJobStatus.Cancelled => OperateEventSeverity.Warning,
        ExecutionJobStatus.Succeeded => OperateEventSeverity.Notice,
        _ => OperateEventSeverity.Info
    };

    private static string? GetParameter(ExecutionJobRecord job, string key)
        => ExecutionJobMetadata.GetParameter(job, key);

    private static string[] GetResourceRefs(ExecutionJobRecord job)
    {
        var raw = GetParameter(job, ExecutionJobParameterKeys.ResourceRefs);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        return raw.Split(
                ExecutionJobParameterKeys.MetadataListSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private sealed record SourcePage(IReadOnlyList<OperateEvent> Matches, string? NextCursor);

    private sealed record SourceRead(List<OperateEvent> Items)
    {
        public static SourceRead Empty { get; } = new([]);

        public bool HasUnreadPages { get; init; }

        public bool HasUnreadableProgress { get; init; }

        public string? DescribeGap() => (HasUnreadPages, HasUnreadableProgress) switch
        {
            (true, true) => $"{UnreadPages}; {UnreadableProgress}",
            (true, false) => UnreadPages,
            (false, true) => UnreadableProgress,
            _ => null,
        };
    }

    private sealed record AuditResourceFilter(string ResourceType, string? ResourceId);
}

internal static partial class ObservabilityFeedLog
{
    [LoggerMessage(EventId = 7401, Level = LogLevel.Warning, Message = "Operate event feed failed to load alert events.")]
    public static partial void AlertSourceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7402, Level = LogLevel.Warning, Message = "Operate event feed failed to load audit events.")]
    public static partial void AuditSourceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7403, Level = LogLevel.Warning, Message = "Operate event feed failed to load job/operation events.")]
    public static partial void JobSourceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7405, Level = LogLevel.Warning, Message = "Operate event feed failed to load release/deploy events.")]
    public static partial void ReleaseSourceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7404, Level = LogLevel.Debug, Message = "Operate event feed could not fetch progress for operation {OperationId}.")]
    public static partial void ProgressFetchFailed(ILogger logger, string operationId, Exception exception);
}
