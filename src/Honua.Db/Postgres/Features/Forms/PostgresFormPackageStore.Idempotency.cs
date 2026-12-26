// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Forms.Packages;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Forms;

internal sealed partial class PostgresFormPackageStore
{
    public async Task<FormIdempotentCreateResult> SaveDraftIdempotentAsync(
        FormDraftCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Idempotency is not { } idempotency)
        {
            return new(await SaveDraftAsync(request.Package, request.Actor, cancellationToken).ConfigureAwait(false));
        }

        if (await FindByIdempotencyAsync(idempotency, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var formId = string.IsNullOrWhiteSpace(request.Package.FormId)
            ? $"form-{Guid.NewGuid():N}"
            : request.Package.FormId.Trim();
        var normalized = ClonePackage(request.Package, formId);
        var spec = new IdempotentInsertSpec
        {
            Normalized = normalized,
            Actor = request.Actor,
            ETag = QuoteETag(Hash(SerializePackage(normalized))),
            Idempotency = idempotency,
        };
        return await InsertWithIdempotencyAsync(spec, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FormIdempotentCreateResult> ReopenIdempotentAsync(
        FormReopenRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Idempotency is not { } idempotency)
        {
            return new(await ReopenAsync(request.FormId, request.PublishedVersion, request.Actor, cancellationToken).ConfigureAwait(false));
        }

        if (await FindByIdempotencyAsync(idempotency, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var source = await GetVersionAsync(request.FormId, request.PublishedVersion, cancellationToken).ConfigureAwait(false);
        if (source is null || !string.Equals(source.Status, FormPackageStatus.Published, StringComparison.OrdinalIgnoreCase))
        {
            return new(null);
        }

        var normalized = ClonePackage(source.Package, request.FormId);
        var spec = new IdempotentInsertSpec
        {
            Normalized = normalized,
            Actor = request.Actor,
            ETag = QuoteETag(Hash($"{Hash(SerializePackage(normalized))}:{Guid.NewGuid():N}")),
            ReopenedFromVersion = request.PublishedVersion,
            Idempotency = idempotency,
        };
        return await InsertWithIdempotencyAsync(spec, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FormIdempotentCreateResult> InsertWithIdempotencyAsync(
        IdempotentInsertSpec spec,
        CancellationToken cancellationToken)
    {
        var formId = spec.Normalized.FormId ?? string.Empty;
        var packageJson = SerializePackage(spec.Normalized);
        var contentHash = Hash(packageJson);
        var policyHash = HashPolicy(spec.Normalized);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        int version;
        try
        {
            version = await GetNextVersionAsync(connection, transaction, formId, cancellationToken).ConfigureAwait(false);
            await UpsertPackageFamilyAsync(connection, transaction, spec.Normalized, version, cancellationToken).ConfigureAwait(false);
            await InsertIdempotentVersionRowAsync(
                (connection, transaction),
                new VersionRowSpec(spec, version, (contentHash, policyHash)),
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (
            ex.SqlState == PostgresErrorCodes.UniqueViolation
            && string.Equals(ex.ConstraintName, "ux_form_package_versions_idempotency", StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return await FindByIdempotencyAsync(spec.Idempotency, cancellationToken).ConfigureAwait(false)
                ?? new(null) { IsConflict = true };
        }

        var saved = await GetVersionAsync(formId, version, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Saved form package version could not be read back.");
        return new(saved);
    }

    private async Task InsertIdempotentVersionRowAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) tx,
        VersionRowSpec row,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_versionsTable} (
                form_id, version, status, package_json, validation_json,
                content_hash, policy_hash, etag, created_at, created_by,
                published_at, published_by, reopened_from_version,
                idempotency_scope, idempotency_actor_hash, idempotency_key, idempotency_request_hash)
            VALUES (
                @form_id, @version, @status, @package_json, NULL,
                @content_hash, @policy_hash, @etag, now(), @created_by,
                NULL, NULL, @reopened_from_version,
                @idempotency_scope, @idempotency_actor_hash, @idempotency_key, @idempotency_request_hash)
            """;

        await using var command = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
        command.Parameters.AddWithValue("form_id", NpgsqlDbType.Text, row.Spec.Normalized.FormId ?? string.Empty);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Integer, row.Version);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, FormPackageStatus.Draft);
        AddVersionMutationParameters(command, row.Spec.Normalized, row.Hashes.ContentHash, row.Hashes.PolicyHash, row.Spec.ETag);
        command.Parameters.AddWithValue("created_by", NpgsqlDbType.Text, row.Spec.Actor);
        command.Parameters.Add(new NpgsqlParameter("reopened_from_version", NpgsqlDbType.Integer)
        {
            Value = row.Spec.ReopenedFromVersion.HasValue ? row.Spec.ReopenedFromVersion.Value : DBNull.Value
        });
        command.Parameters.AddWithValue("idempotency_scope", NpgsqlDbType.Text, row.Spec.Idempotency.Scope);
        command.Parameters.AddWithValue("idempotency_actor_hash", NpgsqlDbType.Text, row.Spec.Idempotency.ActorHash);
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, row.Spec.Idempotency.Key);
        command.Parameters.AddWithValue("idempotency_request_hash", NpgsqlDbType.Text, row.Spec.Idempotency.RequestHash);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<FormIdempotentCreateResult?> FindByIdempotencyAsync(
        FormCreateIdempotency idempotency,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var storedHash = await ReadIdempotencyHashAsync(connection, idempotency, cancellationToken).ConfigureAwait(false);
        if (storedHash is null)
        {
            return null;
        }

        if (!string.Equals(storedHash, idempotency.RequestHash, StringComparison.Ordinal))
        {
            return new(null) { IsConflict = true };
        }

        var sql = SelectVersionSql() + """

            WHERE idempotency_scope = @idempotency_scope
              AND idempotency_actor_hash = @idempotency_actor_hash
              AND idempotency_key = @idempotency_key
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        BindIdempotencyLookup(command, idempotency);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new(ReadVersion(reader))
            : null;
    }

    private async Task<string?> ReadIdempotencyHashAsync(
        NpgsqlConnection connection,
        FormCreateIdempotency idempotency,
        CancellationToken cancellationToken)
    {
        var hashSql = $"""
            SELECT idempotency_request_hash
            FROM {_versionsTable}
            WHERE idempotency_scope = @idempotency_scope
              AND idempotency_actor_hash = @idempotency_actor_hash
              AND idempotency_key = @idempotency_key
            """;
        await using var hashCommand = new NpgsqlCommand(hashSql, connection);
        BindIdempotencyLookup(hashCommand, idempotency);
        return (string?)await hashCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindIdempotencyLookup(NpgsqlCommand command, FormCreateIdempotency idempotency)
    {
        command.Parameters.AddWithValue("idempotency_scope", NpgsqlDbType.Text, idempotency.Scope);
        command.Parameters.AddWithValue("idempotency_actor_hash", NpgsqlDbType.Text, idempotency.ActorHash);
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, idempotency.Key);
    }

    private sealed class IdempotentInsertSpec
    {
        public required FormPackageDocument Normalized { get; init; }
        public required string Actor { get; init; }
        public required string ETag { get; init; }
        public int? ReopenedFromVersion { get; init; }
        public required FormCreateIdempotency Idempotency { get; init; }
    }

    private sealed record VersionRowSpec(
        IdempotentInsertSpec Spec,
        int Version,
        (string ContentHash, string PolicyHash) Hashes);
}
