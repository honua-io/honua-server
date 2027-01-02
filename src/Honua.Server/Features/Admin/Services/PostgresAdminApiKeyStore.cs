// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Admin.Services;

internal sealed class PostgresAdminApiKeyStore(
    NpgsqlDataSource dataSource,
    TimeProvider? timeProvider = null,
    string? schema = null) : IAdminApiKeyStore, Honua.ControlPlane.IExpiredRowSweep
{
    internal const string TableName = "admin_api_keys";

    private const string Columns =
        "id, name, key_prefix, key_hash, permissions, created_at, updated_at, expires_at, last_used_at, rotated_at, revoked_at, created_by, " +
        "allowed_referrers, allowed_ip_ranges, key_salt, issued_to";

    internal const int ListCommandTimeoutSeconds = 15;
    internal const int DefaultMaxAdminApiKeys = 10_000;

    private const int DisplayPrefixLength = 12;
    private const int WriteAttempts = 16;

    // LastUsedAt is diagnostic. Rewriting it on every authenticated call is a write per request.
    private static readonly TimeSpan UsageWriteInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly string _table = Qualify(schema);

    internal static string BuildListSql(string table)
        => $"SELECT {Columns} FROM {table} ORDER BY created_at, id LIMIT @max_rows_plus_one";

    public async Task<IReadOnlyList<AdminApiKeyRecord>> ListAsync(CancellationToken cancellationToken)
    {
        var result = new List<AdminApiKeyRecord>();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(BuildListSql(_table), connection)
        {
            CommandTimeout = ListCommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("max_rows_plus_one", NpgsqlDbType.Integer, DefaultMaxAdminApiKeys + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        EnsureWithinKeyLimit(result.Count, DefaultMaxAdminApiKeys);
        return result;
    }

    internal static void EnsureWithinKeyLimit(int rowCount, int maxRows)
    {
        if (rowCount > maxRows)
        {
            throw new InvalidOperationException(
                $"Admin API key list exceeds the configured read cap of {maxRows} rows.");
        }
    }

    public Task<AdminApiKeyCreateResult> CreateAsync(
        string name,
        IReadOnlyList<string> permissions,
        DateTimeOffset? expiresAt,
        string? createdBy,
        CancellationToken cancellationToken)
        => CreateAsync(name, permissions, expiresAt, new AdminApiKeyIssuer(createdBy), restrictions: null, cancellationToken);

    public async Task<AdminApiKeyCreateResult> CreateAsync(
        string name,
        IReadOnlyList<string> permissions,
        DateTimeOffset? expiresAt,
        AdminApiKeyIssuer issuer,
        AdminApiKeyRestrictions? restrictions,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var key = InMemoryAdminApiKeyStore.GenerateForDurableStore();
        var (hash, salt) = AdminApiKeyHashing.HashSalted(key);
        var record = new AdminApiKeyRecord(
            Guid.NewGuid(), name, DisplayPrefix(key), hash, InMemoryAdminApiKeyStore.NormalizePermissions(permissions),
            now, now, expiresAt, null, null, null, issuer.CreatedBy,
            AdminApiKeyRestrictions.Normalize(restrictions?.AllowedReferrers),
            AdminApiKeyRestrictions.Normalize(restrictions?.AllowedIpRanges),
            salt)
        {
            IssuedTo = issuer.KnownPeople,
        };

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {_table} ({Columns})
            VALUES (@id, @name, @prefix, @hash, @permissions, @created, @updated, @expires, NULL, NULL, NULL, @createdBy,
                    @allowedReferrers, @allowedIpRanges, @salt, @issuedTo)
            """, connection);
        AddInsertParameters(command, record, (hash, salt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return new AdminApiKeyCreateResult(record, key);
    }

    private static void AddInsertParameters(NpgsqlCommand command, AdminApiKeyRecord record, (byte[] Hash, byte[] Salt) digest)
    {
        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.AddWithValue("name", record.Name);
        command.Parameters.AddWithValue("prefix", record.KeyPrefix);
        AddDigestParameters(command, digest);
        command.Parameters.Add(new NpgsqlParameter("permissions", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = record.Permissions.ToArray()
        });
        command.Parameters.AddWithValue("created", record.CreatedAt);
        command.Parameters.AddWithValue("updated", record.UpdatedAt);
        command.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz) { Value = record.ExpiresAt is { } expires ? expires : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("createdBy", NpgsqlDbType.Text) { Value = (object?)record.CreatedBy ?? DBNull.Value });
        command.Parameters.Add(TextArrayOrNull("allowedReferrers", record.AllowedReferrers));
        command.Parameters.Add(TextArrayOrNull("allowedIpRanges", record.AllowedIpRanges));
        command.Parameters.Add(TextArrayOrNull("issuedTo", record.IssuedTo));
    }

    private static void AddDigestParameters(NpgsqlCommand command, (byte[] Hash, byte[] Salt) digest)
    {
        command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = digest.Hash });
        command.Parameters.Add(new NpgsqlParameter("salt", NpgsqlDbType.Bytea) { Value = digest.Salt });
    }

    public async Task<AdminApiKeyRecord?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadOneAsync(connection, id, cancellationToken).ConfigureAwait(false);
    }

    // An approved-operation credential is minted for one approved request and is useless once it
    // expires. Other keys are kept after expiry so that their history stays listable.
    public async Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            WITH expired AS (
                SELECT id FROM {_table}
                WHERE expires_at <= now()
                  AND EXISTS (SELECT 1 FROM unnest(permissions) AS permission WHERE permission LIKE @approved_operation_grants)
                ORDER BY expires_at LIMIT @batch_size FOR UPDATE SKIP LOCKED)
            DELETE FROM {_table} AS credential USING expired WHERE credential.id = expired.id
            """);
        command.Parameters.AddWithValue("approved_operation_grants", AdminApiKeyPermission.ApprovedOperationGrantPrefix + "%");
        command.Parameters.AddWithValue("batch_size", batchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdminApiKeyCreateResult?> RotateAsync(Guid id, IReadOnlyList<string> rotatedBy, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var existing = await ReadOneAsync(connection, id, cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            if (existing is null || !CanRotate(existing, now))
            {
                return null;
            }

            var key = InMemoryAdminApiKeyStore.GenerateForDurableStore();
            // Conditional on the hash just read and on the key still being unrevoked: an
            // unconditional write would put an unrevoked record back over a concurrent revocation.
            await using var command = new NpgsqlCommand($"""
                UPDATE {_table}
                SET key_prefix = @prefix, key_hash = @hash, key_salt = @salt, updated_at = @now, rotated_at = @now, last_used_at = NULL,
                    issued_to = @issuedTo
                WHERE id = @id AND key_hash = @previous AND key_salt IS NOT DISTINCT FROM @previousSalt AND revoked_at IS NULL
                RETURNING {Columns}
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("prefix", DisplayPrefix(key));
            AddDigestParameters(command, AdminApiKeyHashing.HashSalted(key));
            command.Parameters.Add(new NpgsqlParameter("previous", NpgsqlDbType.Bytea) { Value = existing.KeyHash });
            command.Parameters.Add(new NpgsqlParameter("previousSalt", NpgsqlDbType.Bytea) { Value = (object?)existing.KeySalt ?? DBNull.Value });
            command.Parameters.AddWithValue("now", now);
            command.Parameters.Add(TextArrayOrNull("issuedTo", AdminApiKeyIssuer.AfterRotation(existing.IssuedTo, rotatedBy)));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new AdminApiKeyCreateResult(Read(reader), key);
            }
        }

        throw new InvalidOperationException($"Admin API key {id:D} changed on every rotation attempt.");
    }

    // Rotation keeps ExpiresAt, so rotating an expired key would return material that
    // ValidateAsync rejects at once. Approved-operation credentials are single-purpose.
    private static bool CanRotate(AdminApiKeyRecord key, DateTimeOffset now)
        => key.RevokedAt is null
            && !key.Permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant)
            && !(key.ExpiresAt <= now);

    public async Task<AdminApiKeyRecord?> RevokeAsync(Guid id, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET updated_at = @now, revoked_at = COALESCE(revoked_at, @now)
            WHERE id = @id
            RETURNING {Columns}
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("now", now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<AdminApiKeyRecord?> UpdateRestrictionsAsync(
        Guid id,
        AdminApiKeyRestrictions restrictions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(restrictions);
        var now = _timeProvider.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Approved-operation credentials are single-purpose. Leave them unchanged.
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET allowed_referrers = @allowedReferrers,
                allowed_ip_ranges = @allowedIpRanges,
                updated_at = @now
            WHERE id = @id
              AND NOT EXISTS (
                  SELECT 1 FROM unnest(permissions) AS permission
                  WHERE permission LIKE 'admin:operation:%')
            RETURNING {Columns}
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.Add(TextArrayOrNull("allowedReferrers", AdminApiKeyRestrictions.Normalize(restrictions.AllowedReferrers)));
        command.Parameters.Add(TextArrayOrNull("allowedIpRanges", AdminApiKeyRestrictions.Normalize(restrictions.AllowedIpRanges)));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<AdminApiKeyValidationResult?> ValidateAsync(string keyMaterial, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(keyMaterial))
        {
            return null;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var record = await FindMatchingKeyAsync(connection, keyMaterial, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return null;
            }

            var now = _timeProvider.GetUtcNow();
            if (record.KeySalt is not null && record.LastUsedAt is { } lastUsed && now - lastUsed < UsageWriteInterval)
            {
                return new AdminApiKeyValidationResult(record);
            }

            // A lost race (a sibling request rewrote the record first) re-reads: a revoke or
            // rotation then finds nothing and denies, a usage or format write matches again.
            var (hash, salt) = record.KeySalt is null ? AdminApiKeyHashing.HashSalted(keyMaterial) : (record.KeyHash, record.KeySalt);
            var next = record with { KeyHash = hash, KeySalt = salt, LastUsedAt = now, UpdatedAt = now };
            await using var update = CreateRecordUseCommand(connection, record, next);
            await using var written = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await written.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new AdminApiKeyValidationResult(Read(written));
            }
        }

        throw new InvalidOperationException("Admin API key usage changed on every validation attempt.");
    }

    // Records usage and writes the salted digest over an unsalted one. The write is conditional
    // on the key still being the same unrevoked secret that was just verified.
    private NpgsqlCommand CreateRecordUseCommand(NpgsqlConnection connection, AdminApiKeyRecord current, AdminApiKeyRecord next)
    {
        var update = new NpgsqlCommand($"""
            UPDATE {_table}
            SET last_used_at = @now, updated_at = @now, key_hash = @hash, key_salt = @salt
            WHERE id = @id AND key_hash = @previous AND key_salt IS NOT DISTINCT FROM @previousSalt AND revoked_at IS NULL
            RETURNING {Columns}
            """, connection);
        update.Parameters.AddWithValue("id", current.Id);
        update.Parameters.Add(new NpgsqlParameter("previous", NpgsqlDbType.Bytea) { Value = current.KeyHash });
        update.Parameters.Add(new NpgsqlParameter("previousSalt", NpgsqlDbType.Bytea) { Value = (object?)current.KeySalt ?? DBNull.Value });
        AddDigestParameters(update, (next.KeyHash, next.KeySalt!));
        update.Parameters.AddWithValue("now", next.UpdatedAt);
        return update;
    }

    private async Task<AdminApiKeyRecord?> FindMatchingKeyAsync(
        NpgsqlConnection connection, string keyMaterial, CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand($"""
            SELECT {Columns} FROM {_table}
            WHERE ((key_salt IS NULL AND key_hash = @hash) OR (key_salt IS NOT NULL AND key_prefix = @prefix))
              AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at > @now)
            """, connection);
        select.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = AdminApiKeyHashing.HashLegacy(keyMaterial) });
        select.Parameters.AddWithValue("prefix", DisplayPrefix(keyMaterial));
        select.Parameters.AddWithValue("now", _timeProvider.GetUtcNow());
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var candidate = Read(reader);
            if (AdminApiKeyHashing.Verify(keyMaterial, candidate.KeyHash, candidate.KeySalt))
            {
                return candidate;
            }
        }

        return null;
    }

    private async Task<AdminApiKeyRecord?> ReadOneAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_table} WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static AdminApiKeyRecord Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetFieldValue<byte[]>(3),
        reader.GetFieldValue<string[]>(4),
        reader.GetFieldValue<DateTimeOffset>(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<string[]>(12),
        reader.IsDBNull(13) ? null : reader.GetFieldValue<string[]>(13),
        reader.IsDBNull(14) ? null : reader.GetFieldValue<byte[]>(14))
    {
        IssuedTo = reader.IsDBNull(15) ? null : reader.GetFieldValue<string[]>(15),
    };

    private static NpgsqlParameter TextArrayOrNull(string name, IReadOnlyList<string>? values)
        => new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values is { Count: > 0 } ? values.ToArray() : DBNull.Value };

    private static string Qualify(string? schema)
    {
        using var builder = new NpgsqlCommandBuilder();
        return builder.QuoteIdentifier(string.IsNullOrWhiteSpace(schema) ? "honua" : schema.Trim())
            + "." + builder.QuoteIdentifier(TableName);
    }

    private static string DisplayPrefix(string key) => key[..Math.Min(DisplayPrefixLength, key.Length)];
}
