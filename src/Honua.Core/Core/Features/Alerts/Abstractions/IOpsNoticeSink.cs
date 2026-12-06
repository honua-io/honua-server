// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Core.Features.Alerts.Abstractions;

// A message from a background worker to the deployment's own operator, delivered through the ops
// notification channels. Raising one never fails the worker.
public interface IOpsNoticeSink
{
    Task RaiseAsync(OpsNotice notice, CancellationToken cancellationToken = default);
}

public sealed record OpsNotice
{
    public required string Source { get; init; }

    public required AlertSeverity Severity { get; init; }

    public required string Title { get; init; }

    public required string Body { get; init; }

    public required string WhatToDo { get; init; }

    // The same source and identifier enqueue once.
    public required string DedupeIdentifier { get; init; }

    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}
