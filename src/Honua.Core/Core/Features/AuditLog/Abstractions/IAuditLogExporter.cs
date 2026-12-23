// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

public static class AuditExportLimits
{
    public const int MaxRows = 1_000_000;
}

public sealed class AuditExportStatus
{
    public bool Truncated { get; set; }
}

public interface IAuditLogExporter
{
    IAsyncEnumerable<AuditEventRecord> ExportAsync(
        AuditExportFilter filter,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AuditEventRecord> ExportAsync(
        AuditExportFilter filter,
        AuditExportStatus status,
        CancellationToken cancellationToken = default)
        => ExportAsync(filter, cancellationToken);

    Task<bool?> CheckTruncatedAsync(
        AuditExportFilter filter,
        CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(null);
}

public sealed record AuditExportFilter
{
    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }

    public string? Actor { get; init; }

    public string? ActorAgent { get; init; }

    public bool? HasAgent { get; init; }

    public string? ResourceType { get; init; }

    public string? Action { get; init; }

    public int? Limit { get; init; }
}
