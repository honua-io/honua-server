// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.SecurityState;

// Payloads carry identity-provider tokens and PKCE verifiers, so they are protected with the shared
// key ring before they reach the database; the bearer value itself is kept only as a digest.
internal sealed class PostgresSecurityTokenStore(
    JobStoreDatabase database,
    ManagedDataProtection protection)
    : ISecurityTokenStore, IExpiredRowSweep
{
    private const string LiveToken = "kind = @kind AND token_hash = @token_hash AND expires_at > now()";

    private readonly string _tokens = database.Table("security_tokens");
    private readonly IDataProtector _payloadProtector = protection.Provider.CreateProtector("Honua.SecurityTokens.Payload");

    public Task StoreAsync(SecurityTokenKey key, ReadOnlyMemory<byte> payload, TimeSpan lifetime, CancellationToken cancellationToken)
        => WriteAsync(
            key,
            new TokenWrite(payload, "now() + @lifetime", new NpgsqlParameter("lifetime", NpgsqlDbType.Interval) { Value = lifetime }),
            cancellationToken);

    public Task<bool> TryUpdateAsync(SecurityTokenKey key, ReadOnlyMemory<byte> payload, TimeSpan lifetime, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await protection.VerifyCustodyAsync(token).ConfigureAwait(false);
                await using var command = new NpgsqlCommand(
                    $"UPDATE {_tokens} SET payload = @payload, expires_at = now() + @lifetime WHERE {LiveToken}",
                    connection);
                var tokenHash = AddKeyParameters(command, key);
                command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Bytea)
                {
                    Value = RowProtector(key, tokenHash).Protect(payload.ToArray())
                });
                command.Parameters.Add(new NpgsqlParameter("lifetime", NpgsqlDbType.Interval) { Value = lifetime });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task RestoreAsync(SecurityTokenKey key, StoredSecurityToken token, CancellationToken cancellationToken)
        => WriteAsync(
            key,
            new TokenWrite(
                token.Payload,
                "@expires_at",
                new NpgsqlParameter("expires_at", NpgsqlDbType.TimestampTz) { Value = token.ExpiresAt.ToUniversalTime() }),
            cancellationToken);

    public Task<StoredSecurityToken?> FindAsync(SecurityTokenKey key, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"SELECT payload, expires_at FROM {_tokens} WHERE {LiveToken}", connection);
                return await ReadAsync(command, key, token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task<StoredSecurityToken?> ConsumeAsync(SecurityTokenKey key, CancellationToken cancellationToken)
        => database.ExecuteAsync<StoredSecurityToken?>(
            async (connection, _, token) =>
            {
                await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
                await using var command = new NpgsqlCommand(
                    $"DELETE FROM {_tokens} WHERE {LiveToken} RETURNING payload, expires_at", connection, transaction);
                var stored = await ReadAsync(command, key, token).ConfigureAwait(false);
                if (stored is null)
                {
                    return null;
                }

                // Keep the row when custody cannot be verified, even if Data Protection opened it with a cached key.
                await protection.VerifyCustodyAsync(token).ConfigureAwait(false);
                await transaction.CommitSafelyAsync(token).ConfigureAwait(false);
                return stored;
            },
            StatementRepeat.NotAfterSend,
            cancellationToken);

    public Task RevokeAsync(SecurityTokenKey key, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"DELETE FROM {_tokens} WHERE kind = @kind AND token_hash = @token_hash",
                    connection);
                AddKeyParameters(command, key);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, _, token) =>
            {
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH expired AS (
                        SELECT kind, token_hash FROM {_tokens}
                        WHERE expires_at <= now()
                        ORDER BY expires_at LIMIT @batch_size FOR UPDATE SKIP LOCKED)
                    DELETE FROM {_tokens} AS stored USING expired
                    WHERE stored.kind = expired.kind AND stored.token_hash = expired.token_hash
                    """,
                    connection);
                command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private Task WriteAsync(SecurityTokenKey key, TokenWrite write, CancellationToken cancellationToken)
        => database.ExecuteAsync(
            async (connection, token) =>
            {
                await protection.VerifyCustodyAsync(token).ConfigureAwait(false);
                await using var command = new NpgsqlCommand(
                    $"""
                    INSERT INTO {_tokens} (kind, token_hash, payload, expires_at)
                    VALUES (@kind, @token_hash, @payload, {write.ExpiresAtExpression})
                    ON CONFLICT (kind, token_hash) DO UPDATE SET payload = EXCLUDED.payload, expires_at = EXCLUDED.expires_at
                    """,
                    connection);
                var tokenHash = AddKeyParameters(command, key);
                command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Bytea)
                {
                    Value = RowProtector(key, tokenHash).Protect(write.Payload.ToArray())
                });
                command.Parameters.Add(write.ExpiryParameter.Clone());
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            },
            StatementRepeat.SafeToRepeat,
            cancellationToken);

    private async Task<StoredSecurityToken?> ReadAsync(
        NpgsqlCommand command,
        SecurityTokenKey key,
        CancellationToken cancellationToken)
    {
        var tokenHash = AddKeyParameters(command, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var protectedPayload = reader.GetFieldValue<byte[]>(0);
            byte[] payload;
            try
            {
                payload = RowProtector(key, tokenHash).Unprotect(protectedPayload);
            }
            catch (CryptographicException)
            {
                // Preserve reads of legacy rows (including 91-day revocation markers) during upgrade;
                // writes always re-protect with the row-bound sub-protector.
                payload = _payloadProtector.Unprotect(protectedPayload);
            }

            return new StoredSecurityToken(payload, reader.GetFieldValue<DateTimeOffset>(1));
        }
        catch (CryptographicException) when (key.Kind != SecurityTokenKind.PortalPrincipalRevocation)
        {
            // An unreadable credential refuses authentication. Revocation checks must surface the failure.
            return null;
        }
    }

    private IDataProtector RowProtector(SecurityTokenKey key, byte[] tokenHash)
    {
        var kind = key.Kind.ToString();
        return _payloadProtector.CreateProtector(
            $"kind:{kind.Length}:{kind}",
            $"hash:{Convert.ToHexStringLower(tokenHash)}");
    }

    private static byte[] AddKeyParameters(NpgsqlCommand command, SecurityTokenKey key)
    {
        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(key.Value));
        command.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = key.Kind.ToString() });
        command.Parameters.Add(new NpgsqlParameter("token_hash", NpgsqlDbType.Bytea)
        {
            Value = tokenHash
        });
        return tokenHash;
    }

    private sealed record TokenWrite(ReadOnlyMemory<byte> Payload, string ExpiresAtExpression, NpgsqlParameter ExpiryParameter);
}
