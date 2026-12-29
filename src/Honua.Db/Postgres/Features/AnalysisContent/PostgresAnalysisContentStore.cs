// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.AnalysisContent;

internal sealed class PostgresAnalysisContentStore : IAnalysisContentStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ITenantContext? _tenantContext;
    private readonly string _itemsTable;
    private readonly string _versionsTable;
    private readonly string _artifactsTable;

    public PostgresAnalysisContentStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null,
        ITenantContext? tenantContext = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        _tenantContext = tenantContext;
        _itemsTable = SchemaSearchPath.QualifyTable("analysis_content_items", schemaName);
        _versionsTable = SchemaSearchPath.QualifyTable("analysis_content_versions", schemaName);
        _artifactsTable = SchemaSearchPath.QualifyTable("analysis_result_artifacts", schemaName);
    }

    private string? CurrentTenantId => TenantOwnership.Normalize(_tenantContext?.TenantId);

    public Task<AnalysisContentItem> CreateItemAsync(
        AnalysisContentItem item,
        AnalysisContentVersion version,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(version);
            AnalysisContentRasterSourcePolicy.EnsureRasterSourcesCanPersist(version);
            var effectiveItem = item with { TenantId = ResolveWriteTenant(item.TenantId) };

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await InsertItemAsync(connection, transaction, effectiveItem, cancellationToken).ConfigureAwait(false);
                await InsertVersionAsync(connection, transaction, version, cancellationToken).ConfigureAwait(false);
                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
                return effectiveItem;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw new AnalysisContentStoreConflictException(
                    "Analysis content item conflicts with an existing record.",
                    ex);
            }
        });

    public Task<AnalysisContentItem?> GetItemAsync(
        string itemId,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            var tenantId = CurrentTenantId;
            var tenantFilter = tenantId is not null ? " AND tenant_id = @tenant_id" : string.Empty;
            var sql = $"""
                SELECT item_id, kind, name, title, owner_id, visibility, current_version,
                       current_version_id, lifecycle, created_at, updated_at, created_by,
                       tenant_id
                FROM {_itemsTable}
                WHERE item_id = @item_id{tenantFilter}
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@item_id", itemId);
            AddTenantParameter(command, tenantId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadItem(reader)
                : null;
        });

    public Task<AnalysisContentVersion> AddVersionAsync(
        string itemId,
        AnalysisContentVersion version,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(version);
            AnalysisContentRasterSourcePolicy.EnsureRasterSourcesCanPersist(version);

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var exists = await ItemExistsForUpdateAsync(connection, transaction, itemId, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw new KeyNotFoundException("Analysis content item was not found.");
            }

            try
            {
                await InsertVersionAsync(connection, transaction, version, cancellationToken).ConfigureAwait(false);
                await UpdateCurrentVersionAsync(connection, transaction, version, cancellationToken).ConfigureAwait(false);
                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
                return version;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw new AnalysisContentStoreConflictException(
                    "Analysis content version conflicts with an existing record.",
                    ex);
            }
        });

    public Task<AnalysisContentVersion?> GetVersionAsync(
        string itemId,
        int? version = null,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            var tenantId = CurrentTenantId;
            var tenantFilter = BuildVersionTenantFilter(tenantId);
            var sql = version.HasValue
                ? $"""
                   SELECT v.version_body
                   FROM {_versionsTable} v
                   WHERE v.item_id = @item_id AND v.version = @version{tenantFilter}
                   """
                : $"""
                   SELECT v.version_body
                   FROM {_versionsTable} v
                   WHERE v.item_id = @item_id{tenantFilter}
                   ORDER BY v.version DESC
                   LIMIT 1
                   """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@item_id", itemId);
            if (version.HasValue)
            {
                command.Parameters.AddWithValue("@version", version.Value);
            }

            AddTenantParameter(command, tenantId);

            var payload = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return string.IsNullOrWhiteSpace(payload)
                ? null
                : JsonSerializer.Deserialize(payload, AnalysisContentJsonContext.Default.AnalysisContentVersion);
        });

    public Task<IReadOnlyList<AnalysisContentVersion>> ListVersionsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync<IReadOnlyList<AnalysisContentVersion>>(async () =>
        {
            var tenantId = CurrentTenantId;
            var tenantFilter = BuildVersionTenantFilter(tenantId);
            var sql = $"""
                SELECT v.version_body
                FROM {_versionsTable} v
                WHERE v.item_id = @item_id{tenantFilter}
                ORDER BY v.version ASC
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@item_id", itemId);
            AddTenantParameter(command, tenantId);

            var versions = new List<AnalysisContentVersion>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var version = JsonSerializer.Deserialize(
                    reader.GetString(0),
                    AnalysisContentJsonContext.Default.AnalysisContentVersion);
                if (version is not null)
                {
                    versions.Add(version);
                }
            }

            return versions;
        });

    public Task<bool> TryAbandonVersionAsync(
        string itemId,
        int version,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var exists = await ItemExistsForUpdateAsync(connection, transaction, itemId, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            var deleteSql = $"""
                DELETE FROM {_versionsTable}
                WHERE item_id = @item_id AND version = @version
                """;
            await using (var delete = new NpgsqlCommand(deleteSql, connection, transaction))
            {
                delete.Parameters.AddWithValue("@item_id", itemId);
                delete.Parameters.AddWithValue("@version", version);
                var deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (deleted == 0)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            // Rewind only when the deleted row was current. A newer version committed
            // under the same item lock keeps its pointer.
            var rewindSql = $"""
                UPDATE {_itemsTable} AS item
                SET current_version = latest.version,
                    current_version_id = latest.version_id,
                    updated_at = @updated_at
                FROM (
                    SELECT version, version_id
                    FROM {_versionsTable}
                    WHERE item_id = @item_id
                    ORDER BY version DESC
                    LIMIT 1
                ) AS latest
                WHERE item.item_id = @item_id
                  AND item.current_version = @version
                """;
            await using (var rewind = new NpgsqlCommand(rewindSql, connection, transaction))
            {
                rewind.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow);
                rewind.Parameters.AddWithValue("@item_id", itemId);
                rewind.Parameters.AddWithValue("@version", version);
                await rewind.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return true;
        });

    public Task<AnalysisContentItemPage> ListItemsAsync(
        AnalysisContentItemQuery query,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(query);

            var tenantId = CurrentTenantId;
            var lifecycle = (query.Lifecycle ?? AnalysisContentLifecycle.Active).ToString();
            var kindFilter = query.Kind.HasValue ? " AND kind = @kind" : string.Empty;
            var tenantFilter = tenantId is not null ? " AND tenant_id = @tenant_id" : string.Empty;
            var kind = query.Kind?.ToString();

            // Stable order: most-recently-updated first, then by item_id. Backed by
            // idx_analysis_content_items_kind_updated (kind, updated_at DESC, item_id) when a
            // kind filter is supplied. The total count lets callers compute remaining pages.
            var sql = $"""
                SELECT item_id, kind, name, title, owner_id, visibility, current_version,
                       current_version_id, lifecycle, created_at, updated_at, created_by,
                       tenant_id, COUNT(*) OVER () AS total_count
                FROM {_itemsTable}
                WHERE lifecycle = @lifecycle{kindFilter}{tenantFilter}
                ORDER BY updated_at DESC, item_id ASC
                LIMIT @limit OFFSET @offset
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@lifecycle", lifecycle);
            if (kind is not null)
            {
                command.Parameters.AddWithValue("@kind", kind);
            }

            AddTenantParameter(command, tenantId);
            command.Parameters.AddWithValue("@limit", query.Limit);
            command.Parameters.AddWithValue("@offset", query.Offset);

            var items = new List<AnalysisContentItem>();
            long totalCount = 0;
            var sawRow = false;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    items.Add(ReadItem(reader));
                    totalCount = reader.GetInt64(13);
                    sawRow = true;
                }
            }

            // COUNT(*) OVER () only materialises on returned rows; when the requested offset
            // is past the last matching row the page is empty and the window count never
            // appears. Issue a dedicated COUNT in that case so TotalCount still reflects the
            // true filtered total (matching InMemoryAnalysisContentStore, which always reports
            // the full filtered count regardless of the page window).
            if (!sawRow)
            {
                totalCount = await CountItemsAsync(connection, (lifecycle, kindFilter, kind), tenantId, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new AnalysisContentItemPage
            {
                Items = items,
                TotalCount = totalCount
            };
        });

    private async Task<long> CountItemsAsync(
        NpgsqlConnection connection,
        (string Lifecycle, string KindFilter, string? Kind) filter,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var tenantFilter = tenantId is not null ? " AND tenant_id = @tenant_id" : string.Empty;
        var sql = $"""
            SELECT COUNT(*)
            FROM {_itemsTable}
            WHERE lifecycle = @lifecycle{filter.KindFilter}{tenantFilter}
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@lifecycle", filter.Lifecycle);
        if (filter.Kind is not null)
        {
            command.Parameters.AddWithValue("@kind", filter.Kind);
        }

        AddTenantParameter(command, tenantId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? count : 0L;
    }

    public Task<ResultArtifactRecord> UpsertArtifactAsync(
        ResultArtifactRecord artifact,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(artifact);

            var recordJson = JsonSerializer.Serialize(artifact, AnalysisContentJsonContext.Default.ResultArtifactRecord);
            var sql = $"""
                INSERT INTO {_artifactsTable}
                    (artifact_id, result_package_id, job_id, source_item_id, source_version,
                     source_version_id, kind, retention_state, promotion_state, created_at, expires_at, artifact_body)
                VALUES
                    (@artifact_id, @result_package_id, @job_id, @source_item_id, @source_version,
                     @source_version_id, @kind, @retention_state, @promotion_state, @created_at, @expires_at, @artifact_body)
                ON CONFLICT (artifact_id) DO UPDATE SET
                    result_package_id = EXCLUDED.result_package_id,
                    job_id = EXCLUDED.job_id,
                    source_item_id = EXCLUDED.source_item_id,
                    source_version = EXCLUDED.source_version,
                    source_version_id = EXCLUDED.source_version_id,
                    kind = EXCLUDED.kind,
                    retention_state = EXCLUDED.retention_state,
                    promotion_state = EXCLUDED.promotion_state,
                    expires_at = EXCLUDED.expires_at,
                    artifact_body = EXCLUDED.artifact_body
                """;

            var tenantId = CurrentTenantId;
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            if (tenantId is not null)
            {
                await EnsureArtifactWriteTenantAsync(connection, (artifact.ArtifactId, artifact.SourceItemId, tenantId), cancellationToken)
                    .ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@artifact_id", artifact.ArtifactId);
            command.Parameters.AddWithValue("@result_package_id", artifact.ResultPackageId);
            command.Parameters.AddWithValue("@job_id", artifact.JobId);
            command.Parameters.AddWithValue("@source_item_id", artifact.SourceItemId);
            command.Parameters.AddWithValue("@source_version", artifact.SourceVersion);
            command.Parameters.AddWithValue("@source_version_id", artifact.SourceVersionId);
            command.Parameters.AddWithValue("@kind", artifact.Kind.ToString());
            command.Parameters.AddWithValue("@retention_state", artifact.RetentionState.ToString());
            command.Parameters.AddWithValue("@promotion_state", artifact.PromotionState.ToString());
            command.Parameters.AddWithValue("@created_at", artifact.CreatedAt);
            command.Parameters.AddWithValue("@expires_at", (object?)artifact.ExpiresAt ?? DBNull.Value);
            command.Parameters.Add(new NpgsqlParameter("@artifact_body", NpgsqlDbType.Jsonb) { Value = recordJson });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return artifact;
        });

    public Task<ResultArtifactRecord?> GetArtifactAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            var tenantId = CurrentTenantId;
            var tenantFilter = BuildArtifactTenantFilter(tenantId);
            var sql = $"""
                SELECT a.artifact_body
                FROM {_artifactsTable} a
                WHERE a.artifact_id = @artifact_id
                  AND (a.expires_at IS NULL OR a.expires_at > NOW()){tenantFilter}
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@artifact_id", artifactId);
            AddTenantParameter(command, tenantId);

            var payload = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return string.IsNullOrWhiteSpace(payload)
                ? null
                : JsonSerializer.Deserialize(payload, AnalysisContentJsonContext.Default.ResultArtifactRecord);
        });

    public Task<IReadOnlyList<ResultArtifactRecord>> ListArtifactsForJobAsync(
        string jobId,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync<IReadOnlyList<ResultArtifactRecord>>(async () =>
        {
            var tenantId = CurrentTenantId;
            var tenantFilter = BuildArtifactTenantFilter(tenantId);
            var sql = $"""
                SELECT a.artifact_body
                FROM {_artifactsTable} a
                WHERE a.job_id = @job_id
                  AND (a.expires_at IS NULL OR a.expires_at > NOW()){tenantFilter}
                ORDER BY a.created_at ASC, a.artifact_id ASC
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@job_id", jobId);
            AddTenantParameter(command, tenantId);

            var artifacts = new List<ResultArtifactRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var artifact = JsonSerializer.Deserialize(
                    reader.GetString(0),
                    AnalysisContentJsonContext.Default.ResultArtifactRecord);
                if (artifact is not null)
                {
                    artifacts.Add(artifact);
                }
            }

            return artifacts;
        });

    private static async Task<T> TranslateStoreFailuresAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (ServiceUnavailableException ex)
        {
            // The shared connection provider classifies connect failures and broken circuits as
            // ServiceUnavailableException before any raw NpgsqlException reaches this layer, so a
            // real outage opens via OpenConnectionAsync and must be caught here too; otherwise it
            // escapes as a generic 500 instead of the documented retryable 503.
            throw new AnalysisContentStoreUnavailableException(
                "The analysis content store is currently unavailable.",
                ex);
        }
        catch (NpgsqlException ex) when (IsStoreUnavailable(ex))
        {
            throw new AnalysisContentStoreUnavailableException(
                "The analysis content store is currently unavailable.",
                ex);
        }
    }

    private static bool IsStoreUnavailable(NpgsqlException exception)
    {
        // Socket / IO / connect-timeout failures surface as the NpgsqlException base type
        // rather than a server-side PostgresException; treat them as store outages.
        if (exception is not PostgresException postgres)
        {
            return true;
        }

        // Unique violations are request-level conflicts that callers translate separately.
        if (postgres.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }

        // Transient and operational SQL-state classes: connection_exception (08),
        // insufficient_resources (53, e.g. too_many_connections), operator_intervention
        // (57, e.g. admin shutdown / cannot_connect_now), and invalid_authorization (28,
        // e.g. an auth-backend outage). These represent infrastructure unavailability.
        return postgres.IsTransient
            || postgres.SqlState.StartsWith("08", StringComparison.Ordinal)
            || postgres.SqlState.StartsWith("53", StringComparison.Ordinal)
            || postgres.SqlState.StartsWith("57", StringComparison.Ordinal)
            || postgres.SqlState.StartsWith("28", StringComparison.Ordinal);
    }

    private async Task InsertItemAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AnalysisContentItem item,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_itemsTable}
                (item_id, kind, name, title, owner_id, visibility, current_version,
                 current_version_id, lifecycle, created_at, updated_at, created_by, tenant_id)
            VALUES
                (@item_id, @kind, @name, @title, @owner_id, @visibility, @current_version,
                 @current_version_id, @lifecycle, @created_at, @updated_at, @created_by, @tenant_id)
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", item.ItemId);
        command.Parameters.AddWithValue("@kind", item.Kind.ToString());
        command.Parameters.AddWithValue("@name", item.Name);
        command.Parameters.AddWithValue("@title", (object?)item.Title ?? DBNull.Value);
        command.Parameters.AddWithValue("@owner_id", (object?)item.OwnerId ?? DBNull.Value);
        var effectiveTenant = ResolveWriteTenant(item.TenantId);
        command.Parameters.AddWithValue("@tenant_id", (object?)effectiveTenant ?? DBNull.Value);
        command.Parameters.AddWithValue("@visibility", item.Visibility);
        command.Parameters.AddWithValue("@current_version", item.CurrentVersion);
        command.Parameters.AddWithValue("@current_version_id", item.CurrentVersionId);
        command.Parameters.AddWithValue("@lifecycle", item.Lifecycle.ToString());
        command.Parameters.AddWithValue("@created_at", item.CreatedAt);
        command.Parameters.AddWithValue("@updated_at", item.UpdatedAt);
        command.Parameters.AddWithValue("@created_by", (object?)item.CreatedBy ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task InsertVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AnalysisContentVersion version,
        CancellationToken cancellationToken)
    {
        var versionJson = JsonSerializer.Serialize(
            version,
            AnalysisContentJsonContext.Default.AnalysisContentVersion);
        var sql = $"""
            INSERT INTO {_versionsTable}
                (version_id, item_id, version, kind, content_hash, created_at, created_by, version_body)
            VALUES
                (@version_id, @item_id, @version, @kind, @content_hash, @created_at, @created_by, @version_body)
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@version_id", version.VersionId);
        command.Parameters.AddWithValue("@item_id", version.ItemId);
        command.Parameters.AddWithValue("@version", version.Version);
        command.Parameters.AddWithValue("@kind", version.Kind.ToString());
        command.Parameters.AddWithValue("@content_hash", version.ContentHash);
        command.Parameters.AddWithValue("@created_at", version.CreatedAt);
        command.Parameters.AddWithValue("@created_by", (object?)version.CreatedBy ?? DBNull.Value);
        command.Parameters.Add(new NpgsqlParameter("@version_body", NpgsqlDbType.Jsonb) { Value = versionJson });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ItemExistsForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string itemId,
        CancellationToken cancellationToken)
    {
        var tenantId = CurrentTenantId;
        var tenantFilter = tenantId is not null ? " AND tenant_id = @tenant_id" : string.Empty;
        var sql = $"""
            SELECT 1
            FROM {_itemsTable}
            WHERE item_id = @item_id{tenantFilter}
            FOR UPDATE
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@item_id", itemId);
        AddTenantParameter(command, tenantId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null;
    }

    private string? ResolveWriteTenant(string? itemTenantId)
    {
        var explicitTenant = TenantOwnership.Normalize(itemTenantId);
        var currentTenant = CurrentTenantId;
        if (currentTenant is not null && explicitTenant is not null
            && !string.Equals(explicitTenant, currentTenant, StringComparison.Ordinal))
        {
            throw new AnalysisContentStoreValidationException(
                "Analysis content item tenant does not match the active tenant context.",
                "tenant_mismatch");
        }

        return explicitTenant ?? currentTenant;
    }

    private async Task EnsureArtifactWriteTenantAsync(
        NpgsqlConnection connection,
        (string ArtifactId, string SourceItemId, string TenantId) target,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                EXISTS (SELECT 1 FROM {_itemsTable} i WHERE i.item_id = @source_item_id AND i.tenant_id = @tenant_id),
                EXISTS (
                    SELECT 1 FROM {_artifactsTable} a
                    WHERE a.artifact_id = @artifact_id
                      AND NOT EXISTS (SELECT 1 FROM {_itemsTable} i WHERE i.item_id = a.source_item_id AND i.tenant_id = @tenant_id)
                )
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@artifact_id", target.ArtifactId);
        command.Parameters.AddWithValue("@source_item_id", target.SourceItemId);
        command.Parameters.AddWithValue("@tenant_id", target.TenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!reader.GetBoolean(0) || reader.GetBoolean(1))
        {
            throw new AnalysisContentStoreValidationException(
                "Analysis content artifact does not belong to the active tenant context.",
                "tenant_mismatch");
        }
    }

    private string BuildArtifactTenantFilter(string? tenantId)
        => tenantId is null
            ? string.Empty
            : $" AND EXISTS (SELECT 1 FROM {_itemsTable} i WHERE i.item_id = a.source_item_id AND i.tenant_id = @tenant_id)";

    private string BuildVersionTenantFilter(string? tenantId)
        => tenantId is null
            ? string.Empty
            : $" AND EXISTS (SELECT 1 FROM {_itemsTable} i WHERE i.item_id = v.item_id AND i.tenant_id = @tenant_id)";

    private static void AddTenantParameter(NpgsqlCommand command, string? tenantId)
    {
        if (tenantId is not null)
        {
            command.Parameters.AddWithValue("@tenant_id", tenantId);
        }
    }

    private async Task UpdateCurrentVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AnalysisContentVersion version,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {_itemsTable}
            SET current_version = @current_version,
                current_version_id = @current_version_id,
                updated_at = @updated_at
            WHERE item_id = @item_id
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@current_version", version.Version);
        command.Parameters.AddWithValue("@current_version_id", version.VersionId);
        command.Parameters.AddWithValue("@updated_at", version.CreatedAt);
        command.Parameters.AddWithValue("@item_id", version.ItemId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static AnalysisContentItem ReadItem(NpgsqlDataReader reader)
        => new()
        {
            ItemId = reader.GetString(0),
            Kind = Enum.Parse<AnalysisContentKind>(reader.GetString(1), ignoreCase: true),
            Name = reader.GetString(2),
            Title = reader.IsDBNull(3) ? null : reader.GetString(3),
            OwnerId = reader.IsDBNull(4) ? null : reader.GetString(4),
            Visibility = reader.GetString(5),
            CurrentVersion = reader.GetInt32(6),
            CurrentVersionId = reader.GetString(7),
            Lifecycle = Enum.Parse<AnalysisContentLifecycle>(reader.GetString(8), ignoreCase: true),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(9),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(10),
            CreatedBy = reader.IsDBNull(11) ? null : reader.GetString(11),
            TenantId = reader.IsDBNull(12) ? null : reader.GetString(12)
        };
}
