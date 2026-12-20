// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.AuditLog;

internal static class PostgresAuditLinkReader
{
    public const string LinkSelectColumns =
        "audit_id, timestamp, event_type, actor, actor_type, resource_type, resource_id, " +
        "action, outcome, correlation_id, remote_ip, user_agent, details, prev_hash, entry_hash, actor_agent, chain_seq";

    public static AuditChainLink ReadLink(NpgsqlDataReader reader) => new()
    {
        AuditId = reader.GetInt64(0),
        Timestamp = reader.GetFieldValue<DateTimeOffset>(1),
        EventType = ParseEnum(reader.GetString(2), AuditEventType.AdminAction),
        Actor = reader.GetString(3),
        ActorType = ParseEnum(reader.GetString(4), AuditActorType.Anonymous),
        ResourceType = reader.GetString(5),
        ResourceId = reader.IsDBNull(6) ? null : reader.GetString(6),
        Action = reader.GetString(7),
        Outcome = ParseEnum(reader.GetString(8), AuditOutcome.Failure),
        CorrelationId = reader.GetString(9),
        RemoteIp = reader.IsDBNull(10) ? null : reader.GetString(10),
        UserAgent = reader.IsDBNull(11) ? null : reader.GetString(11),
        Details = reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
        PreviousHash = Normalize(reader.IsDBNull(13) ? null : reader.GetString(13)),
        EntryHash = Normalize(reader.IsDBNull(14) ? null : reader.GetString(14)),
        ActorAgent = reader.IsDBNull(15) ? null : reader.GetString(15),
        ChainSequence = reader.IsDBNull(16) ? null : reader.GetInt64(16),
    };

    public static AuditEntryHashInput ToHashInput(in AuditChainLink link) => new()
    {
        PreviousHash = link.PreviousHash,
        Timestamp = link.Timestamp,
        EventType = link.EventType,
        Actor = link.Actor,
        ActorType = link.ActorType,
        ResourceType = link.ResourceType,
        ResourceId = link.ResourceId,
        Action = link.Action,
        Outcome = link.Outcome,
        CorrelationId = link.CorrelationId,
        RemoteIp = link.RemoteIp,
        UserAgent = link.UserAgent,
        Details = link.Details,
        ActorAgent = link.ActorAgent,
        ChainSequence = link.ChainSequence,
    };

    public static bool IsLegacyDigest(in AuditChainLink link)
        => link.EntryHash is { Length: > 0 } entryHash
           && string.Equals(
               AuditEntryHasher.ComputeEntryHash(ToHashInput(in link)),
               entryHash,
               StringComparison.Ordinal);

    public static bool IsKeyedMac(in AuditChainLink link, AuditChainKeySet keys)
    {
        if (link.EntryHash is not { Length: > 0 } entryHash)
        {
            return false;
        }

        var input = ToHashInput(in link);
        return (keys.HasCurrent
                && string.Equals(AuditEntryHasher.ComputeEntryMac(keys.Current.Span, input), entryHash, StringComparison.Ordinal))
            || (keys.HasPrevious
                && string.Equals(AuditEntryHasher.ComputeEntryMac(keys.Previous.Span, input), entryHash, StringComparison.Ordinal));
    }

    public static string? Normalize(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? null : hash.Trim();

    private static TEnum ParseEnum<TEnum>(string value, TEnum fallback) where TEnum : struct
        => Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) ? parsed : fallback;
}
