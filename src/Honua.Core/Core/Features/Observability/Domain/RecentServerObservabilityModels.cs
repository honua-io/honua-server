// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Observability.Domain;

public sealed class RecentServerErrorRecord
{
    public DateTimeOffset RecordedAt { get; init; }

    public Guid EventId { get; init; } = Guid.NewGuid();

    public string InstanceId { get; init; } = string.Empty;

    public string CorrelationId { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    public int StatusCode { get; init; }

    public string Message { get; init; } = string.Empty;

    public string ErrorType { get; init; } = string.Empty;

    public string RouteTemplate { get; init; } = string.Empty;

    public string? Protocol { get; init; }

    public string? Operation { get; init; }

    public string? Service { get; init; }

    public IReadOnlyList<string> LayerIds { get; init; } = [];

    public string? ExceptionType { get; init; }
}

// Stored alongside recent server errors; SQL text is intentionally excluded.
public sealed class SlowDatabaseQueryRecord
{
    public DateTimeOffset RecordedAt { get; init; }

    public Guid EventId { get; init; } = Guid.NewGuid();

    public string InstanceId { get; init; } = string.Empty;

    public string QueryType { get; init; } = string.Empty;

    public double DurationMs { get; init; }

    public int? RowCount { get; init; }

    public string? Protocol { get; init; }

    public string? Service { get; init; }

    public IReadOnlyList<string> LayerIds { get; init; } = [];
}

public sealed class RecentServerEventRetention
{
    public required DateTimeOffset KeepSince { get; init; }

    public required int MaxRowsPerTable { get; init; }
}
