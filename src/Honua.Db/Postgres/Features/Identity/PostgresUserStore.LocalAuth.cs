// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Identity;

internal sealed partial class PostgresUserStore
{
    private volatile bool _passwordColumnEnsured;

    public async Task<ManagedUser?> CreateLocalUserAsync(
        CreateLocalUserInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Username);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.PasswordHash);

        var userId = input.Username.Trim();
        var displayName = string.IsNullOrWhiteSpace(input.DisplayName) ? userId : input.DisplayName.Trim();
        var email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim();
        var roles = NormalizeRoles(input.Roles);
        var now = DateTimeOffset.UtcNow;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsurePasswordHashColumnAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await PostgresUserIdentityLock.AcquireAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);

        var existsSql = $"SELECT 1 FROM {_usersTable} WHERE LOWER(user_id) = LOWER(@user_id) LIMIT 1";
        await using (var checkCmd = new NpgsqlCommand(existsSql, connection, transaction))
        {
            checkCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Varchar, userId);
            if (await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                return null;
            }
        }

        var insertSql = $"""
            INSERT INTO {_usersTable} (
                user_id, external_id, external_issuer, display_name, email,
                provisioning_source, provider_id, is_active, password_hash, created_at, updated_at)
            VALUES (
                @user_id, NULL, NULL, @display_name, @email,
                'local', NULL, TRUE, @password_hash, @created_at, @updated_at)
            """;

        try
        {
            await using var insertCmd = new NpgsqlCommand(insertSql, connection, transaction);
            insertCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Varchar, userId);
            insertCmd.Parameters.AddWithValue("display_name", NpgsqlDbType.Varchar, displayName);
            insertCmd.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, (object?)email ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("password_hash", NpgsqlDbType.Text, input.PasswordHash);
            insertCmd.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, now);
            insertCmd.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }

        await ReplaceRolesAsync(connection, transaction, userId, roles, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        return new ManagedUser
        {
            UserId = userId,
            DisplayName = displayName,
            Email = email,
            ProvisioningSource = "local",
            ProviderId = null,
            IsActive = true,
            Roles = roles,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public async Task<ManagedUser?> UpdateLocalUserPasswordHashAsync(
        string userId,
        string passwordHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(passwordHash))
        {
            return null;
        }

        var normalizedId = userId.Trim();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsurePasswordHashColumnAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await PostgresUserIdentityLock.AcquireAsync(connection, transaction, normalizedId, cancellationToken).ConfigureAwait(false);

        string? canonicalId;
        var findSql = $"SELECT user_id FROM {_usersTable} WHERE LOWER(user_id) = LOWER(@user_id) LIMIT 1";
        await using (var findCmd = new NpgsqlCommand(findSql, connection, transaction))
        {
            findCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Varchar, normalizedId);
            canonicalId = await findCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        if (canonicalId is null)
        {
            return null;
        }

        var updateSql = $"""
            UPDATE {_usersTable}
            SET password_hash = @password_hash, updated_at = NOW()
            WHERE user_id = @user_id
            """;
        await using (var updateCmd = new NpgsqlCommand(updateSql, connection, transaction))
        {
            updateCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Varchar, canonicalId);
            updateCmd.Parameters.AddWithValue("password_hash", NpgsqlDbType.Text, passwordHash);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return await GetUserAsync(canonicalId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LocalUserCredential?> FindLocalUserWithPasswordAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var normalized = username.Trim();
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await EnsurePasswordHashColumnAsync(connection, cancellationToken).ConfigureAwait(false);

            var sql = $"""
                SELECT {UserColumns},
                       u.password_hash,
                       COALESCE(
                           (SELECT array_agg(r.role ORDER BY LOWER(r.role))
                            FROM {_rolesTable} r
                            WHERE r.user_id = u.user_id),
                           ARRAY[]::varchar[]
                       ) AS roles
                FROM {_usersTable} u
                WHERE LOWER(u.user_id) = LOWER(@username)
                  AND u.password_hash IS NOT NULL
                LIMIT 1
                """;

            await using var cmd = new NpgsqlCommand(sql, connection);
            cmd.Parameters.AddWithValue("username", NpgsqlDbType.Varchar, normalized);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var passwordHash = reader.GetString(reader.GetOrdinal("password_hash"));
            var user = new ManagedUser
            {
                UserId = reader.GetString(reader.GetOrdinal("user_id")),
                ExternalId = reader.IsDBNull(reader.GetOrdinal("external_id")) ? null : reader.GetString(reader.GetOrdinal("external_id")),
                ExternalIssuer = reader.IsDBNull(reader.GetOrdinal("external_issuer")) ? null : reader.GetString(reader.GetOrdinal("external_issuer")),
                DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
                Email = reader.IsDBNull(reader.GetOrdinal("email")) ? null : reader.GetString(reader.GetOrdinal("email")),
                ProvisioningSource = reader.GetString(reader.GetOrdinal("provisioning_source")),
                ProviderId = reader.IsDBNull(reader.GetOrdinal("provider_id")) ? null : reader.GetGuid(reader.GetOrdinal("provider_id")),
                IsActive = reader.GetBoolean(reader.GetOrdinal("is_active")),
                Roles = reader.IsDBNull(reader.GetOrdinal("roles")) ? [] : reader.GetFieldValue<string[]>(reader.GetOrdinal("roles")),
                CreatedAt = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
                UpdatedAt = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("updated_at")),
            };

            return new LocalUserCredential(user, passwordHash);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn)
        {
            return null;
        }
    }

    private async Task EnsurePasswordHashColumnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (_passwordColumnEnsured)
        {
            return;
        }

        try
        {
            var sql = $"ALTER TABLE {_usersTable} ADD COLUMN IF NOT EXISTS password_hash TEXT";
            await using var cmd = new NpgsqlCommand(sql, connection);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _passwordColumnEnsured = true;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
        {
            // Table not yet created or role lacks DDL privilege; query path handles UndefinedColumn safely.
        }
    }
}
