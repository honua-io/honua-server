// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed record PostgresVersionManagerOptions
{
    public string? SchemaName { get; init; }
    public IVersionLock? VersionLock { get; init; }
    public LayerReadSecurityResolver? ReadSecurity { get; init; }
    public ILogger? Logger { get; init; }
}

internal sealed partial class PostgresVersionManager : IVersionManager
{
    private const string DefaultVersionSentinel = "sde.default";

    // The (service, version) maintenance lock auto-expires after this lease if a holder crashes
    // mid-reconcile/post, so a stuck lock can never permanently wedge a version. The lease
    // handle renews the lease while the critical section runs.
    private static readonly TimeSpan MaintenanceLockLease = TimeSpan.FromMinutes(15);

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string? _schemaName;
    private readonly IVersionLock _versionLock;
    private readonly string _lockScope;
    private readonly LayerReadSecurityResolver? _readSecurity;
    private readonly ILogger? _logger;

    public PostgresVersionManager(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null,
        IVersionLock? versionLock = null)
        : this(connectionProvider, new PostgresVersionManagerOptions { SchemaName = schemaName, VersionLock = versionLock })
    {
    }

    public PostgresVersionManager(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        PostgresVersionManagerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _schemaName = options.SchemaName;
        _versionLock = options.VersionLock ?? new InProcessVersionLock();
        _readSecurity = options.ReadSecurity;
        _logger = options.Logger;
        // The version registry is scoped to the schema, so the schema name is the natural lock service
        // scope; the version id makes the key globally unique within it.
        _lockScope = string.IsNullOrWhiteSpace(options.SchemaName) ? "honua.versioning" : options.SchemaName!;
    }

    public bool SupportsVersioning => true;

    public async Task<GdbVersion> CreateAsync(CreateVersionRequest request, CancellationToken cancellationToken = default)
    {
        ValidateBranchName(request.VersionName);

        if (string.IsNullOrWhiteSpace(request.Owner))
        {
            throw new ArgumentException("Version owner is required.", nameof(request));
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        _ = await FeatureChangePrefix.SettleAsync(connection, cancellationToken).ConfigureAwait(false);

        // Sequence allocations include uncommitted writes; the merge base must only include committed changes.
        const string sql = """
            WITH committed_generation AS (
                SELECT honua.feature_change_read_horizon() AS generation
            )
            INSERT INTO honua.gdb_versions (version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, service_id)
            SELECT @name, @owner, @parent, @access, 0, generation, generation, @description, @service_id
            FROM committed_generation
            RETURNING version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("name", request.VersionName);
        command.Parameters.AddWithValue("owner", request.Owner);
        command.Parameters.AddWithValue("parent", (object?)request.ParentVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("access", (short)request.Access);
        command.Parameters.AddWithValue("description", (object?)request.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("service_id", (object?)request.ServiceId ?? DBNull.Value);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Failed to create branch version.");
            }

            return ReadVersion(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DuplicateVersionNameException(request.VersionName, ex);
        }
    }

    public Task<bool> DeleteAsync(Guid versionId, CancellationToken cancellationToken = default)
        => RunUnderVersionLockAsync(
            versionId,
            async token =>
            {
                // ON DELETE CASCADE on honua.version_edits removes the overlay rows with the registry row.
                // Guard state NOT IN (1, 2) (Reconciling, Posting) in SQL as defense in depth.
                await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(token).ConfigureAwait(false);
                await using var command = new NpgsqlCommand(
                    "DELETE FROM honua.gdb_versions WHERE version_id = @id AND state NOT IN (1, 2)", connection);
                command.Parameters.AddWithValue("id", versionId);
                var affected = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return affected > 0;
            },
            cancellationToken);

    public async Task<GdbVersion?> AlterAsync(AlterVersionRequest request, CancellationToken cancellationToken = default)
    {
        if (request.VersionName is not null)
        {
            ValidateBranchName(request.VersionName);
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            UPDATE honua.gdb_versions
            SET version_name = COALESCE(@name, version_name),
                access = COALESCE(@access, access),
                description = CASE WHEN @description_set THEN @description ELSE description END,
                modified_at = now()
            WHERE version_id = @id
            RETURNING version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", request.VersionId);
        command.Parameters.AddWithValue("name", (object?)request.VersionName ?? DBNull.Value);
        command.Parameters.AddWithValue("access", request.Access.HasValue ? (short)request.Access.Value : (object)DBNull.Value);
        command.Parameters.AddWithValue("description_set", request.Description is not null);
        command.Parameters.AddWithValue("description", (object?)request.Description ?? DBNull.Value);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return ReadVersion(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DuplicateVersionNameException(request.VersionName ?? string.Empty, ex);
        }
    }

    public async Task<IReadOnlyList<GdbVersion>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id
            FROM honua.gdb_versions
            WHERE state <> 3
            ORDER BY created_at
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        var results = ImmutableArray.CreateBuilder<GdbVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadVersion(reader));
        }

        return results.ToImmutable();
    }

    public Task<VersionContext?> ResolveAsync(string? gdbVersion, CancellationToken cancellationToken = default)
        => ResolveAsync(gdbVersion, callerOwner: null, cancellationToken);

    public async Task<VersionContext?> ResolveAsync(
        string? gdbVersion,
        string? callerOwner,
        CancellationToken cancellationToken = default)
    {
        // Absent/empty or the DEFAULT sentinel resolves to DEFAULT (byte-identical base path).
        if (string.IsNullOrWhiteSpace(gdbVersion) ||
            gdbVersion.Trim().Equals(DefaultVersionSentinel, StringComparison.OrdinalIgnoreCase))
        {
            return VersionContext.Default;
        }

        var version = await FindByIdentityAsync(
                new VersionIdentityLookup(gdbVersion.Trim(), callerOwner, VersionVisibilityScope.IncludePrivate),
                cancellationToken)
            .ConfigureAwait(false);
        return version is null ? null : VersionContext.ForVersion(version.Value);
    }

    public Task<GdbVersion?> ResolveVisibleAsync(
        VersionIdentityLookup lookup,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(lookup.GdbVersion) ||
            lookup.GdbVersion.Trim().Equals(DefaultVersionSentinel, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<GdbVersion?>(null);
        }

        return FindByIdentityAsync(
            new VersionIdentityLookup(lookup.GdbVersion.Trim(), lookup.CallerOwner, lookup.Visibility),
            cancellationToken);
    }

    private async Task<GdbVersion?> FindByIdentityAsync(
        VersionIdentityLookup lookup,
        CancellationToken cancellationToken)
    {
        var gdbVersion = lookup.GdbVersion!;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Accept an explicit version-id GUID, or the advertised owner.name identity (case-insensitive).
        if (Guid.TryParse(gdbVersion, out var versionId))
        {
            const string byIdSql = """
                SELECT version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id
                FROM honua.gdb_versions
                WHERE version_id = @id AND state <> 3
                  AND (@include_private OR access <> @private_access OR (@caller IS NOT NULL AND LOWER(owner) = LOWER(@caller)))
                """;
            await using var byId = new NpgsqlCommand(byIdSql, connection);
            byId.Parameters.AddWithValue("id", versionId);
            AddVisibilityParameters(byId, lookup);
            return await ReadSingleAsync(byId, cancellationToken).ConfigureAwait(false);
        }

        // Match the wire identity (owner + name, without qualifying a name that already starts with
        // the owner) so a dotted branch name is not split on the last dot. A bare name has no dot and
        // matches version_name across owners; the caller's own row wins, then the oldest.
        // position() is used instead of LIKE so an owner that contains '_' or '%' is not a pattern.
        const string byNameSql = """
            SELECT version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id
            FROM (
                SELECT version_id, version_name, owner, parent_version, access, state,
                       common_ancestor_gen, branch_gen, description, created_at, modified_at, service_id,
                       CASE
                           WHEN position(LOWER(owner) || '.' IN LOWER(version_name)) = 1
                           THEN version_name
                           ELSE owner || '.' || version_name
                       END AS wire_name
                FROM honua.gdb_versions
                WHERE state <> 3
                  AND (@include_private OR access <> @private_access OR (@caller IS NOT NULL AND LOWER(owner) = LOWER(@caller)))
            ) AS versions
            WHERE LOWER(wire_name) = LOWER(@id)
               OR (position('.' IN @id) = 0 AND LOWER(version_name) = LOWER(@id))
            ORDER BY
                CASE WHEN LOWER(wire_name) = LOWER(@id) THEN 0 ELSE 1 END,
                CASE WHEN @caller IS NOT NULL AND LOWER(owner) = LOWER(@caller) THEN 0 ELSE 1 END,
                created_at
            LIMIT 1
            """;
        await using var byName = new NpgsqlCommand(byNameSql, connection);
        byName.Parameters.AddWithValue("id", gdbVersion);
        AddVisibilityParameters(byName, lookup);
        return await ReadSingleAsync(byName, cancellationToken).ConfigureAwait(false);
    }

    private static void AddVisibilityParameters(NpgsqlCommand command, VersionIdentityLookup lookup)
    {
        command.Parameters.AddWithValue("include_private", lookup.Visibility == VersionVisibilityScope.IncludePrivate);
        command.Parameters.AddWithValue("private_access", (short)VersionAccess.Private);
        command.Parameters.AddWithValue("caller", NpgsqlDbType.Text, (object?)lookup.CallerOwner ?? DBNull.Value);
    }

    private static async Task<GdbVersion?> ReadSingleAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadVersion(reader);
    }

    private static void ValidateBranchName(string? versionName)
    {
        if (string.IsNullOrWhiteSpace(versionName)
            || versionName.StartsWith('.')
            || versionName.EndsWith('.')
            || versionName.Contains("..", StringComparison.Ordinal)
            || versionName.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)
            || versionName.Equals(DefaultVersionSentinel, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("versionName is not a valid branch name.", nameof(versionName));
        }
    }

    private static GdbVersion ReadVersion(NpgsqlDataReader reader) => new()
    {
        VersionId = reader.GetGuid(0),
        VersionName = reader.GetString(1),
        Owner = reader.GetString(2),
        ParentVersion = reader.IsDBNull(3) ? null : reader.GetGuid(3),
        Access = (VersionAccess)reader.GetInt16(4),
        State = (VersionState)reader.GetInt16(5),
        CommonAncestorGeneration = reader.GetInt64(6),
        BranchGeneration = reader.GetInt64(7),
        Description = reader.IsDBNull(8) ? null : reader.GetString(8),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(9),
        ModifiedAt = reader.GetFieldValue<DateTimeOffset>(10),
        ServiceId = reader.FieldCount > 11 && !reader.IsDBNull(11) ? reader.GetString(11) : null,
    };
}
