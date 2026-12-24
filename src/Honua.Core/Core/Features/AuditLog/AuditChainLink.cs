// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog;

// Retired keys are ordered from the most recently retired to the oldest.
internal readonly record struct AuditChainKeySet(
    ReadOnlyMemory<byte> Current, params IReadOnlyList<ReadOnlyMemory<byte>> Retired)
{
    public bool HasCurrent => AuditChainKeyMaterial.IsConfigured(Current);

    public int Count => Retired.Count + 1;
}

internal readonly struct AuditChainLink
{
    public AuditChainLink()
    {
    }

    public long AuditId { get; init; }

    public DateTimeOffset Timestamp { get; init; }

    public AuditEventType EventType { get; init; }

    public string Actor { get; init; } = string.Empty;

    public AuditActorType ActorType { get; init; }

    // Agent identity is independent of the credential type stored in ActorType.
    public string? ActorAgent { get; init; }

    public string ResourceType { get; init; } = string.Empty;

    public string? ResourceId { get; init; }

    public string Action { get; init; } = string.Empty;

    public AuditOutcome Outcome { get; init; }

    public string CorrelationId { get; init; } = string.Empty;

    public string? RemoteIp { get; init; }

    public string? UserAgent { get; init; }

    public string Details { get; init; } = string.Empty;

    public string? PreviousHash { get; init; }

    public string? EntryHash { get; init; }

    public long? ChainSequence { get; init; }
}
