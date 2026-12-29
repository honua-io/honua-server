// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class McpOpsObservabilityReader
{
    private const string KindAll = "all";
    private const string KindErrors = "errors";
    private const string KindSlowQueries = "slowQueries";

    public async Task<JsonElement> ListRecentErrorsAsync(
        ClaimsPrincipal principal,
        McpOpsRecentErrorsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var (includeErrors, includeSlowQueries) = ParseRecentErrorsKind(argument.Kind);
        var filter = (Service: Clean(argument.Service), LayerId: Clean(argument.LayerId), Limit: ClampPageSize(argument.PageSize));
        var sources = (_services.GetService<RecentErrorBuffer>(), _services.GetService<IRecentServerObservabilityStore>());
        var sourceErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        var call = (sourceErrors, cancellationToken);

        var errors = includeErrors
            ? await ReadRecentErrorItemsAsync(sources, filter, call).ConfigureAwait(false)
            : RecentErrorsReadResult<OpsRecentErrorItemResponse>.Empty;
        var slowQueries = includeSlowQueries
            ? await ReadSlowQueryItemsAsync(sources.Item2, filter, call).ConfigureAwait(false)
            : RecentErrorsReadResult<OpsSlowQueryItemResponse>.Empty;

        return Serialize(BuildRecentErrorsResponse(errors, slowQueries, sourceErrors),
            ObservabilityJsonContext.Default.OpsRecentErrorsResponse);
    }

    private static OpsRecentErrorsResponse BuildRecentErrorsResponse(
        RecentErrorsReadResult<OpsRecentErrorItemResponse> errors,
        RecentErrorsReadResult<OpsSlowQueryItemResponse> slowQueries,
        Dictionary<string, string> sourceErrors)
    {
        var hasSourceErrors = sourceErrors.Count > 0;
        var truncated = errors.Truncated || slowQueries.Truncated;
        var timestamps = errors.Items.Select(item => item.RecordedAt)
            .Concat(slowQueries.Items.Select(item => item.RecordedAt));
        return new OpsRecentErrorsResponse
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Errors = errors.Items,
            SlowQueries = slowQueries.Items,
            PartialResult = hasSourceErrors || truncated,
            SourceErrors = hasSourceErrors ? sourceErrors : null,
            EvidencePosture = BuildEventPosture(
                EvidencePostureVocabulary.SourceIds.OpsRecentErrors,
                "recent-server-events",
                requestedFrom: null,
                requestedTo: null,
                timestamps,
                hasMore: truncated,
                partial: hasSourceErrors),
        };
    }

    private static (bool IncludeErrors, bool IncludeSlowQueries) ParseRecentErrorsKind(string? rawKind)
        => Clean(rawKind)?.ToLowerInvariant() switch
        {
            null or KindAll => (true, true),
            KindErrors => (true, false),
            "slowqueries" => (false, true),
            _ => throw new GeoprocessingValidationException(
                $"Unsupported kind '{rawKind}'. Expected '{KindAll}', '{KindErrors}', or '{KindSlowQueries}'.")
        };

    private static async Task<RecentErrorsReadResult<OpsRecentErrorItemResponse>> ReadRecentErrorItemsAsync(
        (RecentErrorBuffer? Buffer, IRecentServerObservabilityStore? Store) sources,
        (string? Service, string? LayerId, int Limit) filter,
        (Dictionary<string, string> SourceErrors, CancellationToken CancellationToken) call)
    {
        var fetchLimit = filter.Service is not null || filter.LayerId is not null ? MaxPageSize : filter.Limit;
        var (entries, sourceTruncated) = await LoadErrorEntriesAsync(sources, fetchLimit, call).ConfigureAwait(false);
        var matched = entries
            .Where(entry => MatchesFilter(entry.Service, entry.LayerIds, (filter.Service, filter.LayerId)))
            .ToArray();
        var items = matched
            .Take(filter.Limit)
            .Select(MapRecentError)
            .ToArray();
        return new RecentErrorsReadResult<OpsRecentErrorItemResponse>
        {
            Items = items,
            Truncated = sourceTruncated || matched.Length > filter.Limit,
        };
    }

    private static async Task<(IReadOnlyList<RecentErrorEntry> Entries, bool SourceTruncated)> LoadErrorEntriesAsync(
        (RecentErrorBuffer? Buffer, IRecentServerObservabilityStore? Store) sources,
        int limit,
        (Dictionary<string, string> SourceErrors, CancellationToken CancellationToken) call)
    {
        var local = sources.Buffer?.Snapshot() ?? [];
        var bufferFull = sources.Buffer is not null && local.Count >= sources.Buffer.Capacity;
        if (sources.Store is null)
        {
            return (local, bufferFull);
        }

        try
        {
            var persisted = await sources.Store.ListRecentErrorsAsync(limit, call.CancellationToken)
                .ConfigureAwait(false);
            var merged = SharedRecentServerEventWriter.MergeErrors(
                local, persisted, Math.Max(limit, sources.Buffer?.Capacity ?? limit));
            return (merged, persisted.Count >= limit);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            call.SourceErrors["recentErrors"] = ex.GetType().Name;
            return (local, bufferFull);
        }
    }

    private static async Task<RecentErrorsReadResult<OpsSlowQueryItemResponse>> ReadSlowQueryItemsAsync(
        IRecentServerObservabilityStore? store,
        (string? Service, string? LayerId, int Limit) filter,
        (Dictionary<string, string> SourceErrors, CancellationToken CancellationToken) call)
    {
        if (store is null)
        {
            return RecentErrorsReadResult<OpsSlowQueryItemResponse>.Empty;
        }

        try
        {
            var fetchLimit = filter.Service is not null || filter.LayerId is not null ? MaxPageSize : filter.Limit;
            var records = await store.ListSlowQueriesAsync(fetchLimit, call.CancellationToken)
                .ConfigureAwait(false);
            var matched = records
                .Where(record => MatchesFilter(record.Service, record.LayerIds, (filter.Service, filter.LayerId)))
                .ToArray();
            var items = matched
                .Take(filter.Limit)
                .Select(MapSlowQuery)
                .ToArray();
            return new RecentErrorsReadResult<OpsSlowQueryItemResponse>
            {
                Items = items,
                Truncated = records.Count >= fetchLimit || matched.Length > filter.Limit,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            call.SourceErrors["slowQueries"] = ex.GetType().Name;
            return RecentErrorsReadResult<OpsSlowQueryItemResponse>.Empty;
        }
    }

    private readonly record struct RecentErrorsReadResult<T>
    {
        public static RecentErrorsReadResult<T> Empty => new() { Items = [] };

        public required IReadOnlyList<T> Items { get; init; }

        public bool Truncated { get; init; }
    }

    private static bool MatchesFilter(
        string? entryService,
        IReadOnlyList<string>? entryLayerIds,
        (string? Service, string? LayerId) filter)
    {
        if (filter.Service is not null && !string.Equals(entryService, filter.Service, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filter.LayerId is not null
            && (entryLayerIds is null || !entryLayerIds.Any(id => string.Equals(id, filter.LayerId, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        return true;
    }

    private static OpsRecentErrorItemResponse MapRecentError(RecentErrorEntry entry)
        => new()
        {
            RecordedAt = entry.Timestamp,
            InstanceId = entry.InstanceId,
            CorrelationId = entry.CorrelationId,
            Path = entry.Path,
            RouteTemplate = entry.RouteTemplate,
            StatusCode = entry.StatusCode,
            Message = DiagnosticTextRedactor.ScrubText(entry.Message),
            ErrorType = entry.ErrorType,
            ExceptionType = entry.ExceptionType,
            Protocol = entry.Protocol,
            Operation = entry.Operation,
            Service = entry.Service,
            LayerIds = entry.LayerIds ?? [],
        };

    private static OpsSlowQueryItemResponse MapSlowQuery(SlowDatabaseQueryRecord record)
        => new()
        {
            RecordedAt = record.RecordedAt,
            InstanceId = record.InstanceId.Length == 0 ? null : record.InstanceId,
            QueryType = record.QueryType,
            DurationMs = record.DurationMs,
            RowCount = record.RowCount,
            Protocol = record.Protocol,
            Service = record.Service,
            LayerIds = record.LayerIds,
        };
}
