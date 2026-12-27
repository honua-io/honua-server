// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.Abstractions;

public interface ISceneJobStore
{
    Task UpsertAsync(SceneJobRecord record, CancellationToken cancellationToken = default);

    Task<SceneJobRecord?> GetAsync(string jobId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SceneJobRecord>> ListAsync(
        string? sceneId = null,
        string? status = null,
        CancellationToken cancellationToken = default);

    Task<SceneJobRecord?> GetLatestForSceneAsync(string sceneId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SceneJobRecord>> GetLatestBySceneAsync(CancellationToken cancellationToken = default);

    Task<bool> RequestCancelAsync(string jobId, CancellationToken cancellationToken = default);

    Task<bool> IsCancelRequestedAsync(string jobId, CancellationToken cancellationToken = default);

    Task<int> FailOrphanedJobsAsync(
        string activeOwnerInstanceId,
        TimeSpan staleAfter,
        CancellationToken cancellationToken = default);
}

public sealed record SceneJobRecord
{
    public required string JobId { get; init; }

    public required string SourceKind { get; init; }

    public required string Status { get; init; }

    public string? SceneId { get; init; }

    public string? DisplayName { get; init; }

    public string? SourceReference { get; init; }

    public required string BaseUrl { get; init; }

    public string? SchemaName { get; init; }

    public string? OwnerInstanceId { get; init; }

    public int? TileCount { get; init; }

    public int? FileCount { get; init; }

    public long? ByteSize { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public SceneLimitDiagnostic? Limit { get; init; }

    public bool CancelRequested { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}
