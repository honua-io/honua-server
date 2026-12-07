// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Temporal.Abstractions;

public interface ITemporalCorrectiveJobSink
{
    // The work delegate must never delete change-log history.
    Task<(string JobId, string Status)> SubmitAsync(
        TemporalCorrectiveJob job,
        CancellationToken cancellationToken = default);
}

public sealed record TemporalCorrectiveJob
{
    public required string OperationName { get; init; }

    public required string ServiceId { get; init; }

    public required int LayerId { get; init; }

    public required Func<CancellationToken, Task> Work { get; init; }

    // The tenant that submitted the job; status reads are limited to that tenant.
    public string? TenantId { get; init; }
}
