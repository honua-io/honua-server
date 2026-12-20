// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private static string NormalizeOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new ArgumentException("Session owner is required.", nameof(owner));
        }

        return owner.Trim();
    }

    private static TimeSpan ResolveSessionLease(TimeSpan? requested)
    {
        var lease = requested ?? DefaultSessionLease;
        if (lease <= TimeSpan.Zero || lease > MaxSessionLease)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requested),
                $"Session lease duration must be between zero and {MaxSessionLease.TotalHours} hours.");
        }

        return lease;
    }

    private static VersionSessionInfo ReadSession(NpgsqlDataReader reader) => new()
    {
        SessionId = reader.GetGuid(0),
        VersionId = reader.GetGuid(1),
        Mode = (VersionSessionMode)reader.GetInt16(2),
        Owner = reader.GetString(3),
        AcquiredAt = reader.GetFieldValue<DateTimeOffset>(4),
        LastHeartbeatAt = reader.GetFieldValue<DateTimeOffset>(5),
        ExpiresAt = reader.GetFieldValue<DateTimeOffset>(6),
        Moment = reader.GetInt64(7),
    };

    private readonly record struct SessionTx(
        NpgsqlConnection Connection,
        NpgsqlTransaction Transaction,
        Guid VersionId);

    internal readonly record struct SessionGuard
    {
        public required NpgsqlConnection Connection { get; init; }

        public required NpgsqlTransaction Transaction { get; init; }

        public required Guid VersionId { get; init; }

        public string? CallerOwner { get; init; }
    }

    private readonly record struct EditSessionAttempt
    {
        public required string Owner { get; init; }
        public Guid? SessionId { get; init; }
        public required VersionState State { get; init; }
        public required long Moment { get; init; }
        public required TimeSpan Lease { get; init; }
    }

    private readonly record struct ReadSessionAttempt
    {
        public required string Owner { get; init; }
        public Guid? SessionId { get; init; }
        public required long Moment { get; init; }
        public required TimeSpan Lease { get; init; }
    }

    private readonly record struct NewSessionRow
    {
        public required string Owner { get; init; }
        public required VersionSessionMode Mode { get; init; }
        public required long Moment { get; init; }
        public required TimeSpan Lease { get; init; }
    }
}
