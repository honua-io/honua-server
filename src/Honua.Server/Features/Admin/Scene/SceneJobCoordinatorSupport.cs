// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.Scene;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin.Scene;

internal sealed class SceneJobEntry : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private bool _cancelRequested;
    private bool _disposed;
    private string _status = SceneJobStatusNames.Queued;
    private string? _sceneId;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _completedAt;
    private int? _tileCount;
    private int? _fileCount;
    private long? _byteSize;
    private string[] _warnings = [];
    private string? _errorCode;
    private string? _errorMessage;
    private SceneLimitDiagnostic? _limit;

    public SceneJobEntry(string jobId, SceneJobSubmission submission, DateTimeOffset createdAt)
    {
        JobId = jobId;
        SourceKind = submission.SourceKind.ToWireValue();
        _sceneId = submission.RequestedSceneId;
        DisplayName = submission.DisplayName;
        BaseUrl = submission.BaseUrl.TrimEnd('/');
        CreatedAt = createdAt;
    }

    public string JobId { get; }
    public string SourceKind { get; }
    public string? DisplayName { get; }
    public string BaseUrl { get; }
    public string? SourceReference { get; init; }
    public string? Schema { get; init; }
    public string? OwnerInstanceId { get; init; }
    public DateTimeOffset CreatedAt { get; }
    public CancellationToken CancellationToken => _cancellation.Token;

    public void RequestCancel()
    {
        lock (_gate)
        {
            _cancelRequested = true;
            if (_status == SceneJobStatusNames.Queued)
            {
                _status = SceneJobStatusNames.Cancelled;
                _completedAt = DateTimeOffset.UtcNow;
            }

            if (!_disposed)
            {
                _cancellation.Cancel();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancellation.Dispose();
        }
    }

    public void MarkRunning()
    {
        lock (_gate)
        {
            _status = SceneJobStatusNames.Running;
            _startedAt = DateTimeOffset.UtcNow;
        }
    }

    public void MarkSucceeded(SceneJobExecutionResult result)
    {
        lock (_gate)
        {
            _status = SceneJobStatusNames.Succeeded;
            _sceneId = result.SceneId;
            _tileCount = result.TileCount;
            _fileCount = result.FileCount;
            _byteSize = result.ByteSize;
            _warnings = result.Warnings.ToArray();
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public void MarkFailed(string errorCode, string errorMessage)
    {
        lock (_gate)
        {
            _status = SceneJobStatusNames.Failed;
            _errorCode = errorCode;
            _errorMessage = errorMessage;
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public void MarkLimitExceeded(SceneLimitDiagnostic limit)
    {
        lock (_gate)
        {
            _limit = limit;
            MarkFailed(limit.Code, limit.Message);
        }
    }

    public void MarkCancelled()
    {
        lock (_gate)
        {
            _status = SceneJobStatusNames.Cancelled;
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public SceneJobRecord ToRecord()
    {
        lock (_gate)
        {
            return new SceneJobRecord
            {
                JobId = JobId,
                SourceKind = SourceKind,
                Status = _status,
                SceneId = _sceneId,
                DisplayName = DisplayName,
                SourceReference = SourceReference,
                BaseUrl = BaseUrl,
                SchemaName = Schema,
                OwnerInstanceId = OwnerInstanceId,
                TileCount = _tileCount,
                FileCount = _fileCount,
                ByteSize = _byteSize,
                Warnings = _warnings.ToArray(),
                ErrorCode = _errorCode,
                ErrorMessage = _errorMessage,
                Limit = _limit,
                CancelRequested = _cancelRequested,
                CreatedAt = CreatedAt,
                StartedAt = _startedAt,
                CompletedAt = _completedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }
    }

    public SceneJobSnapshot ToSnapshot() => SceneJobSnapshotMapper.FromRecord(ToRecord());
}

internal static class SceneJobSnapshotMapper
{
    public static SceneJobSnapshot FromRecord(SceneJobRecord record)
    {
        string? tilesetUrl = null;
        string? i3sUrl = null;
        if (record.Status == SceneJobStatusNames.Succeeded && !string.IsNullOrWhiteSpace(record.SceneId))
        {
            tilesetUrl = SceneUrls.AbsoluteTilesetUrl(record.BaseUrl, record.SceneId);
            i3sUrl = string.Concat(record.BaseUrl, "/rest/services/", Uri.EscapeDataString(record.SceneId), "/SceneServer");
        }

        return new SceneJobSnapshot
        {
            JobId = record.JobId,
            SourceKind = record.SourceKind,
            Status = record.Status,
            SceneId = record.SceneId,
            DisplayName = record.DisplayName,
            SourceReference = record.SourceReference,
            StatusUrl = $"/api/v1/admin/scenes/jobs/{record.JobId}",
            TilesetUrl = tilesetUrl,
            I3sUrl = i3sUrl,
            TileCount = record.TileCount,
            FileCount = record.FileCount,
            ByteSize = record.ByteSize,
            Warnings = record.Warnings.ToArray(),
            ErrorCode = record.ErrorCode,
            ErrorMessage = record.ErrorMessage,
            Limit = record.Limit,
            CreatedAt = record.CreatedAt,
            StartedAt = record.StartedAt,
            CompletedAt = record.CompletedAt,
        };
    }

    public static SceneJobLifecycleSummary ToLifecycleSummary(SceneJobSnapshot snapshot) => new(
        snapshot.JobId,
        snapshot.SourceKind,
        snapshot.Status,
        snapshot.SceneId,
        snapshot.DisplayName,
        snapshot.ByteSize,
        snapshot.FileCount,
        snapshot.Warnings,
        snapshot.CreatedAt,
        snapshot.CompletedAt);

    public static SceneJobCancelOutcome? TerminalOutcomeFor(string status) => status switch
    {
        SceneJobStatusNames.Cancelled => SceneJobCancelOutcome.AlreadyCancelled,
        SceneJobStatusNames.Succeeded or SceneJobStatusNames.Failed => SceneJobCancelOutcome.AlreadyTerminal,
        _ => null,
    };
}

internal readonly record struct SceneJobRunInvocation
{
    public required SceneJobEntry Entry { get; init; }
    public required Func<IServiceProvider, CancellationToken, Task<SceneJobExecutionResult>> Work { get; init; }
    public required SceneJobLease Lease { get; init; }
}

internal enum SceneJobCancelOutcome
{
    NotFound,
    Cancelled,
    AlreadyCancelled,
    AlreadyTerminal,
}

internal sealed record SceneJobCancelResult(SceneJobCancelOutcome Outcome, SceneJobSnapshot? Job);

internal sealed class SceneJobRecoveryHostedService(
    SceneJobCoordinator coordinator,
    ILogger<SceneJobRecoveryHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await coordinator.RecoverOrphanedJobsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            SceneJobCoordinator.SceneJobCoordinatorLog.PersistFailed(logger, "<recovery>", ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed record SceneJobSubmission
{
    public required SceneSourceKind SourceKind { get; init; }
    public required string? RequestedSceneId { get; init; }
    public required string? DisplayName { get; init; }
    public required string BaseUrl { get; init; }
}

internal sealed record SceneJobExecutionResult(
    string SceneId,
    int? TileCount,
    int? FileCount,
    long? ByteSize,
    IReadOnlyList<string> Warnings);

internal sealed record SceneJobSnapshot
{
    public required string JobId { get; init; }
    public required string SourceKind { get; init; }
    public required string Status { get; init; }
    public required string? SceneId { get; init; }
    public required string? DisplayName { get; init; }
    public required string? SourceReference { get; init; }
    public required string StatusUrl { get; init; }
    public required string? TilesetUrl { get; init; }
    public required string? I3sUrl { get; init; }
    public required int? TileCount { get; init; }
    public required int? FileCount { get; init; }
    public required long? ByteSize { get; init; }
    public required string[] Warnings { get; init; }
    public required string? ErrorCode { get; init; }
    public required string? ErrorMessage { get; init; }
    public required SceneLimitDiagnostic? Limit { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset? StartedAt { get; init; }
    public required DateTimeOffset? CompletedAt { get; init; }
}
