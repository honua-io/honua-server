// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    // Telemetry source name "Honua" matches the registered OTel source so reconcile/post spans are
    // collected alongside the rest of the platform.
    private static readonly ActivitySource VersioningActivitySource = new("Honua", "1.0.0");

    private async Task<TResult> RunUnderVersionLockAsync<TResult>(
        Guid versionId,
        Func<CancellationToken, CancellationToken, Task<TResult>> work,
        CancellationToken cancellationToken)
    {
        await using var handle = await _versionLock
            .TryAcquireAsync(_lockScope, versionId, MaintenanceLockLease, cancellationToken)
            .ConfigureAwait(false) ?? throw new VersionLockedException(versionId);
        using var whileHeld = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.LockLostToken);
        try
        {
            return await work(whileHeld.Token, handle.LockLostToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            handle.LockLostToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new VersionLockedException(versionId);
        }
    }

    private Task<TResult> RunUnderVersionLockAsync<TResult>(
        Guid versionId,
        Func<CancellationToken, Task<TResult>> work,
        CancellationToken cancellationToken)
        => _versionLock.RunExclusiveAsync(
            new VersionLockRequest(_lockScope, versionId, MaintenanceLockLease), work, cancellationToken);

    // Reconcile/post core with its conflict-resolution layer (ADR-0051). Reconcile
    // diffs DEFAULT feature_changes since the version's merge base against the version's tagged overlay
    // edits. For overlapping (layer_id, objectid) pairs it loads the three-way base/DEFAULT/version
    // images and:
    //   * auto-merges disjoint field-level edits (a feature edited in both the branch and DEFAULT but on
    //     DISJOINT attribute sets is merged into the overlay, not flagged);
    //   * classifies the rest as genuine conflicts (overlapping fields, geometry-vs-geometry,
    //     update-vs-delete) and either auto-resolves them per the supplied policy
    //     (last-write-wins / version-wins / default-wins) or persists them as pending conflicts for
    //     manual review and blocks post.
    // A clean reconcile (no remaining conflicts) advances common_ancestor_gen. Post (only when
    // conflict-free) replays the version's net overlay rows onto the live DEFAULT features table in one
    // transaction and advances the generation through the existing change-tracking trigger.
    //
    // ADR-vs-reality note: ADR-0051 says post replays "via the shared IFeatureWriter". IFeatureWriter's
    // Feature model cannot preserve a branch-created row's explicit objectid (CreateAsync auto-assigns)
    // and round-trips attributes through a typed dictionary, so branch creates would lose their stable
    // OID and JSONB fidelity. Post therefore replays the net overlay rows with direct parameterized SQL
    // against the same base `features` table (and its change-tracking trigger), preserving objectid and
    // the raw JSONB image, inside a single transaction. Read/edit still flow through the shared pipeline.
    //
    // Production hardening: reconcile/post (and a conflicting resolve) run under a durable
    // (service, version) lock (IVersionLock) so concurrent maintenance for the same version is
    // serialized; a contended lock surfaces VersionLockedException for a clear in-progress 409. The
    // clean-reconcile conflict-clear + common-ancestor advance commit in one transaction so a crash
    // cannot desync the durable conflict set from the cursor, and a re-run recomputes the same set from
    // the durable overlay (idempotent/resumable). The synchronous engine here is the fast path; the
    // canonical async wrapper (IVersionJobRunner) calls these same methods on a durable, pollable job.

    public Task<VersionReconcileResult> ReconcileAsync(
        Guid versionId,
        VersionReconcilePolicy policy = VersionReconcilePolicy.None,
        VersionConflictDetection detection = VersionConflictDetection.ByAttribute,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        return RunUnderVersionLockAsync(
            versionId,
            (token, lockLost) => ReconcileUnderLockAsync(versionId, new ReconcileOptions(policy, detection), (token, lockLost)),
            cancellationToken);
    }

    private readonly record struct ReconcileOptions(VersionReconcilePolicy Policy, VersionConflictDetection Detection);

    private async Task<VersionReconcileResult> ReconcileUnderLockAsync(
        Guid versionId,
        ReconcileOptions options,
        (CancellationToken Token, CancellationToken LockLost) tokens)
    {
        var (policy, detection) = options;
        var (cancellationToken, lockLostToken) = tokens;
        using var activity = VersioningActivitySource.StartActivity("Version.Reconcile", ActivityKind.Internal);
        activity?.SetTag("honua.version.id", versionId.ToString());
        activity?.SetTag("honua.version.service", _lockScope);
        activity?.SetTag("honua.version.policy", policy.ToString());
        activity?.SetTag("honua.version.conflict_detection", detection.ToString());

        var version = await LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Version {versionId} does not exist.");

        await SetVersionStateAsync(versionId, VersionState.Reconciling, cancellationToken).ConfigureAwait(false);
        try
        {
            // The visible generation and the overlap scan share one REPEATABLE READ snapshot.
            // last_value includes nextval calls from transactions that have not committed, so advancing
            // the ancestor to it skips those DEFAULT edits forever.
            var analysis = await AnalyzeOverlapsAsync(versionId, version.CommonAncestorGeneration, detection, cancellationToken)
                .ConfigureAwait(false);

            // Disjoint field-level edits auto-merge into the overlay so post carries both sides.
            foreach (var merge in analysis.AutoMerges)
            {
                await ApplyFieldMergeAsync(versionId, merge, cancellationToken).ConfigureAwait(false);
            }

            var autoResolved = 0;
            var unresolved = ImmutableArray.CreateBuilder<VersionReconcileConflict>();
            foreach (var conflict in analysis.Conflicts)
            {
                if (policy != VersionReconcilePolicy.None &&
                    await TryAutoResolveAsync(versionId, conflict, policy, cancellationToken).ConfigureAwait(false))
                {
                    autoResolved++;
                    continue;
                }

                unresolved.Add(conflict.ToReport());
            }

            // Persist the unresolved set and advance the merge base atomically in one transaction so a
            // crash mid-reconcile cannot leave the durable conflict set and the common-ancestor cursor
            // disagreeing. A re-run after a restart recomputes from the durable overlay +
            // feature_changes and rewrites the same pending set, so reconcile is idempotent/resumable.
            var canPost = unresolved.Count == 0;
            await PersistConflictsAndAdvanceAsync(
                versionId,
                unresolved,
                canPost ? analysis.VisibleGeneration : (long?)null,
                cancellationToken).ConfigureAwait(false);

            activity?.SetTag("honua.version.conflict_count", unresolved.Count);
            activity?.SetTag("honua.version.auto_resolved_count", autoResolved);
            activity?.SetTag("honua.version.can_post", canPost);
            activity?.SetTag("honua.version.outcome", canPost ? "clean" : "conflicts");
            activity?.SetStatus(ActivityStatusCode.Ok);

            return new VersionReconcileResult(
                canPost ? ImmutableArray<VersionReconcileConflict>.Empty : unresolved.ToImmutable(),
                CanPost: canPost,
                NewCommonAncestorGeneration: canPost ? analysis.VisibleGeneration : version.CommonAncestorGeneration,
                AutoResolvedCount: autoResolved);
        }
        finally
        {
            await ResetVersionStateIfOwnedAsync(versionId, VersionState.Reconciling, lockLostToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<VersionReconcileConflict>> GetPendingConflictsAsync(
        Guid versionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT layer_id, objectid, conflict_type,
                   base_attributes::text, default_attributes::text, version_attributes::text,
                   base_geometry_wkt, default_geometry_wkt, version_geometry_wkt, field_diffs::text
            FROM honua.version_conflicts
            WHERE version_id = @version AND status = 0
            ORDER BY layer_id, objectid
            """, connection);
        command.Parameters.AddWithValue("version", versionId);

        var results = new List<VersionReconcileConflict>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var fieldDiffsJson = reader.IsDBNull(9) ? null : reader.GetString(9);
            results.Add(new VersionReconcileConflict(
                reader.GetInt32(0),
                reader.GetInt64(1),
                (ReplicaConflictType)reader.GetInt16(2),
                BaseAttributesJson: reader.IsDBNull(3) ? null : reader.GetString(3),
                DefaultAttributesJson: reader.IsDBNull(4) ? null : reader.GetString(4),
                VersionAttributesJson: reader.IsDBNull(5) ? null : reader.GetString(5),
                BaseGeometryWkt: reader.IsDBNull(6) ? null : reader.GetString(6),
                DefaultGeometryWkt: reader.IsDBNull(7) ? null : reader.GetString(7),
                VersionGeometryWkt: reader.IsDBNull(8) ? null : reader.GetString(8),
                FieldDiffs: DeserializeFieldDiffs(fieldDiffsJson)));
        }

        return results;
    }

    public Task<VersionConflictResolutionResult> ResolveConflictsAsync(
        Guid versionId,
        IReadOnlyList<VersionConflictResolution> resolutions,
        CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        ArgumentNullException.ThrowIfNull(resolutions);

        // A manual resolve rewrites the overlay, so it takes the reconcile/post lock.
        return RunUnderVersionLockAsync(
            versionId,
            token => ResolveConflictsUnderLockAsync(versionId, resolutions, token),
            cancellationToken);
    }

    private async Task<VersionConflictResolutionResult> ResolveConflictsUnderLockAsync(
        Guid versionId,
        IReadOnlyList<VersionConflictResolution> resolutions,
        CancellationToken cancellationToken)
    {
        // Not rewritten as .Where(...).Count(): each resolution requires a sequential
        // awaited DB call, which plain synchronous LINQ cannot express.
        var resolved = 0;
        foreach (var resolution in resolutions)
        {
            resolved += await ApplyManualResolutionAsync(versionId, resolution, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        }

        var remaining = await CountPendingConflictsAsync(versionId, cancellationToken).ConfigureAwait(false);
        return new VersionConflictResolutionResult(resolved, remaining, CanPost: remaining == 0);
    }

    public Task<VersionPostResult> PostAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        return RunUnderVersionLockAsync(
            versionId,
            (token, lockLost) => PostUnderLockAsync(versionId, (token, lockLost)),
            cancellationToken);
    }

    private async Task<VersionPostResult> PostUnderLockAsync(
        Guid versionId,
        (CancellationToken Token, CancellationToken LockLost) tokens)
    {
        var (cancellationToken, lockLostToken) = tokens;
        using var activity = VersioningActivitySource.StartActivity("Version.Post", ActivityKind.Internal);
        activity?.SetTag("honua.version.id", versionId.ToString());
        activity?.SetTag("honua.version.service", _lockScope);

        // Only used to verify the version exists (throws below); the loaded record itself is unused here.
        _ = await LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Version {versionId} does not exist.");

        // Post is refused while pending (unresolved) conflicts remain for the version; the caller must
        // reconcile clean, auto-resolve via policy, or manually resolve first.
        var pending = await CountPendingConflictsAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (pending > 0)
        {
            activity?.SetTag("honua.version.conflict_count", pending);
            activity?.SetTag("honua.version.outcome", "blocked_by_conflicts");
            activity?.SetStatus(ActivityStatusCode.Ok);
            return new VersionPostResult(Posted: false, AppliedChanges: 0, ServerGeneration: 0, BlockedByConflicts: true);
        }

        await SetVersionStateAsync(versionId, VersionState.Posting, cancellationToken).ConfigureAwait(false);
        try
        {
            var replay = await ReplayOverlayOntoDefaultAsync(versionId, cancellationToken).ConfigureAwait(false);

            // A clean CountPendingConflictsAsync only reflects the conflict set computed by the LAST
            // reconcile. The version lock serializes reconcile/post for THIS version but does not block
            // DEFAULT writers, so a DEFAULT edit committed between that reconcile and this post would be
            // silently overwritten by the whole-row overlay replay (lost update). ReplayOverlayOntoDefault
            // re-validates each overlay row's captured base_* image against the LIVE DEFAULT row inside the
            // post transaction; if any update/delete target diverged, it rolls back and reports the
            // divergent keys here so the caller must reconcile again instead of clobbering.
            if (replay.Conflicted)
            {
                // The replay transaction has already rolled back. Persist the drifted keys as pending
                // conflicts on a new connection so the block is visible and a later reconcile, whose
                // ancestor did not skip the in-flight generation, can refresh the same rows.
                await PersistDriftBlockedConflictsAsync(versionId, replay.ConflictingKeys, cancellationToken)
                    .ConfigureAwait(false);
                activity?.SetTag("honua.version.conflict_count", replay.ConflictingKeys.Count);
                activity?.SetTag("honua.version.outcome", "blocked_by_default_drift");
                activity?.SetStatus(ActivityStatusCode.Ok);
                return new VersionPostResult(Posted: false, AppliedChanges: 0, ServerGeneration: 0, BlockedByConflicts: true);
            }

            await AdvanceCommonAncestorAsync(versionId, replay.ServerGeneration, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("honua.version.applied_changes", replay.Applied);
            activity?.SetTag("honua.version.server_generation", replay.ServerGeneration);
            activity?.SetTag("honua.version.outcome", "posted");
            activity?.SetStatus(ActivityStatusCode.Ok);
            return new VersionPostResult(Posted: true, AppliedChanges: replay.Applied, ServerGeneration: replay.ServerGeneration, BlockedByConflicts: false);
        }
        finally
        {
            await ResetVersionStateIfOwnedAsync(versionId, VersionState.Posting, lockLostToken).ConfigureAwait(false);
        }
    }

    private async Task<OverlayReplayResult> ReplayOverlayOntoDefaultAsync(
        Guid versionId,
        CancellationToken cancellationToken)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);

        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var __ = transaction;

        // Optimistic-concurrency guard: an update/delete overlay row may only be replayed when the
        // LIVE DEFAULT row still matches the base image the branch captured on first touch. If DEFAULT was
        // edited since (committed by a concurrent DEFAULT writer the version lock cannot block), the
        // whole-row replay would silently discard that committed edit. Detect every diverged
        // (layer_id, objectid) target BEFORE writing, inside this transaction, and abort the post when any
        // exists so the operator must reconcile again. IS NOT DISTINCT FROM makes the comparison NULL-safe
        // (a NULL base must match a NULL live value); geometry is compared by binary identity so any
        // re-write of the DEFAULT geometry counts as drift, matching the strict lost-update semantics.
        // Inserts (operation = 1) carry no base image and create a new objectid, so they are not guarded
        // here. FOR UPDATE on the matched DEFAULT rows pins them for the duration of the transaction so a
        // DEFAULT writer cannot slip a committed edit between this check and the replay.
        // Pin the live DEFAULT rows targeted by this version's update/delete overlay rows so a concurrent
        // DEFAULT writer cannot slip a committed edit between the drift check below and the replay. This is
        // a separate INNER-JOIN lock because Postgres rejects FOR UPDATE on the nullable side of an outer
        // join: the drift detection needs a LEFT JOIN (to spot an update target whose DEFAULT row vanished),
        // but only rows that actually exist in DEFAULT can be — and need to be — locked. Locking these rows
        // first holds them for the remainder of the transaction, so the subsequent LEFT-JOIN drift query
        // observes a stable snapshot of every target that still exists.
        await using (var lockCommand = new NpgsqlCommand(
            $"""
            SELECT f.objectid
            FROM {featuresTable} f
            JOIN honua.version_edits ve
              ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            WHERE ve.version_id = @version
              AND ve.operation IN (2, 3)
            FOR UPDATE OF f
            """,
            connection)
        { Transaction = transaction })
        {
            lockCommand.Parameters.AddWithValue("version", versionId);
            await using var lockReader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await lockReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Drain: the lock is the side effect; the rows themselves are re-evaluated below.
            }
        }

        var conflictingKeys = new List<(int LayerId, long ObjectId)>();
        await using (var driftCommand = new NpgsqlCommand(
            $"""
            SELECT ve.layer_id, ve.objectid
            FROM honua.version_edits ve
            LEFT JOIN {featuresTable} f
              ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            WHERE ve.version_id = @version
              AND ve.operation IN (2, 3)
              -- A branch delete whose DEFAULT row is already gone is a convergent no-op (DEFAULT
              -- reached the desired end state), not drift — exclude it so it does not spuriously
              -- block the post. Every other update/delete target must still match its captured base.
              AND NOT (ve.operation = 3 AND f.objectid IS NULL)
              AND NOT ({DefaultMatchesBaseSql})
            """,
            connection)
        { Transaction = transaction })
        {
            driftCommand.Parameters.AddWithValue("version", versionId);
            await using var reader = await driftCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                conflictingKeys.Add((reader.GetInt32(0), reader.GetInt64(1)));
            }
        }

        if (conflictingKeys.Count > 0)
        {
            // DEFAULT drifted under at least one update/delete target. Roll back so nothing is overwritten;
            // the caller surfaces a conflict and the operator must re-reconcile against the new DEFAULT.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new OverlayReplayResult(Applied: 0, ServerGeneration: 0, Conflicted: true, ConflictingKeys: conflictingKeys);
        }

        var applied = 0;

        // Deletes: remove DEFAULT rows the branch deleted, only while DEFAULT still matches the captured
        // base image (defense-in-depth alongside the drift pre-check above).
        await using (var deleteCommand = new NpgsqlCommand(
            $"DELETE FROM {featuresTable} f USING honua.version_edits ve " +
            "WHERE ve.version_id = @version AND ve.operation = 3 AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid " +
            $"AND {DefaultMatchesBaseSql}",
            connection)
        { Transaction = transaction })
        {
            deleteCommand.Parameters.AddWithValue("version", versionId);
            applied += await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Updates: overwrite DEFAULT geometry/attributes for branch-updated rows, only while DEFAULT still
        // matches the captured base image.
        await using (var updateCommand = new NpgsqlCommand(
            $"UPDATE {featuresTable} f SET geometry = ve.geometry, attributes = ve.attributes " +
            "FROM honua.version_edits ve " +
            "WHERE ve.version_id = @version AND ve.operation = 2 AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid " +
            $"AND {DefaultMatchesBaseSql}",
            connection)
        { Transaction = transaction })
        {
            updateCommand.Parameters.AddWithValue("version", versionId);
            applied += await updateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Inserts: add branch-created rows, preserving the branch-allocated objectid.
        await using (var insertCommand = new NpgsqlCommand(
            $"INSERT INTO {featuresTable} (objectid, layer_id, geometry, attributes) " +
            "SELECT ve.objectid, ve.layer_id, ve.geometry, ve.attributes FROM honua.version_edits ve " +
            "WHERE ve.version_id = @version AND ve.operation = 1",
            connection)
        { Transaction = transaction })
        {
            insertCommand.Parameters.AddWithValue("version", versionId);
            applied += await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Clear the overlay in the same transaction so a crash cannot leave a posted-but-not-cleared branch.
        await using (var clearCommand = new NpgsqlCommand(
            "DELETE FROM honua.version_edits WHERE version_id = @version", connection)
        { Transaction = transaction })
        {
            clearCommand.Parameters.AddWithValue("version", versionId);
            await clearCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // The ancestor must cover the replayed rows, or later reconciles see them as DEFAULT edits.
        var postedThrough = await ReadVisibleHeadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        // Committed. The token still carries version-lock loss; a cancelled post leaves the overlay
        // cleared, so a retry replays nothing and advances the ancestor.
        var serverGeneration = await FeatureChangePrefix.SettleAndReadHorizonAsync(
            connection, postedThrough, cancellationToken).ConfigureAwait(false);
        return new OverlayReplayResult(applied, serverGeneration, Conflicted: false, ConflictingKeys: conflictingKeys);
    }

    // The newest generation this transaction sees, including its own uncommitted rows.
    private static async Task<long> ReadVisibleHeadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT GREATEST(honua.feature_change_read_horizon(), COALESCE(MAX(generation), 0))::BIGINT FROM honua.feature_changes",
            connection,
            transaction);
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private sealed record OverlayReplayResult(
        int Applied,
        long ServerGeneration,
        bool Conflicted,
        IReadOnlyList<(int LayerId, long ObjectId)> ConflictingKeys);

    private async Task<GdbVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT version_id, version_name, owner, parent_version, access, state, common_ancestor_gen, branch_gen, description, created_at, modified_at
            FROM honua.gdb_versions
            WHERE version_id = @id
            """, connection);
        command.Parameters.AddWithValue("id", versionId);
        return await ReadSingleAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OverlapAnalysis> AnalyzeOverlapsAsync(
        Guid versionId,
        long commonAncestorGen,
        VersionConflictDetection detection,
        CancellationToken cancellationToken)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        await AdvancePrefixAsync(cancellationToken).ConfigureAwait(false);

        // OpenTransactionAsync sets search_path before BEGIN, so the first statement starts the snapshot.
        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);
        await using var txScope = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var transactionScope = transaction;

        // The ancestor this reconcile records is the published prefix (migration 241): every generation
        // at or below it has committed or rolled back, so an in-flight lower one is never skipped. A
        // change analysed above it is seen again by the next reconcile, where a resolved one matches its
        // rebased base and a pending one is still pending.
        var (visibleGeneration, analysedThrough) = await ReadAnalysisBoundsAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);

        // default_changes: the net DEFAULT operation per (layer_id, objectid) since the merge base, up to
        // the newest generation this snapshot sees, which is the state of the live rows it joins.
        // For each overlapping overlay row, join the live DEFAULT row (NULL when DEFAULT deleted it) and
        // the branch's captured base image. Geometry is rendered to WKT for display only.
        await using var command = new NpgsqlCommand($"""
            WITH default_changes AS (
                SELECT layer_id, objectid,
                       (array_agg(operation ORDER BY generation DESC))[1] AS last_op
                FROM honua.feature_changes
                WHERE version_id IS NULL AND generation > @ancestor AND generation <= @through
                GROUP BY layer_id, objectid
            )
            SELECT ve.layer_id, ve.objectid, ve.operation AS branch_op, dc.last_op AS default_op,
                   ve.base_attributes::text   AS base_attrs,
                   f.attributes::text         AS default_attrs,
                   ve.attributes::text        AS version_attrs,
                   ST_AsText(ve.base_geometry) AS base_geom,
                   ST_AsText(f.geometry)       AS default_geom,
                   ST_AsText(ve.geometry)      AS version_geom,
                   ({DefaultMatchesBaseSql}) AS default_matches_base
            FROM honua.version_edits ve
            JOIN default_changes dc ON dc.layer_id = ve.layer_id AND dc.objectid = ve.objectid
            LEFT JOIN {featuresTable} f ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            WHERE ve.version_id = @version
            """, connection)
        { Transaction = transaction };
        command.Parameters.AddWithValue("ancestor", commonAncestorGen);
        command.Parameters.AddWithValue("through", analysedThrough);
        command.Parameters.AddWithValue("version", versionId);

        var conflicts = new List<OverlapConflict>();
        var merges = new List<FieldMerge>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var (conflict, merge) = ClassifyOverlap(OverlapRow.Read(reader), detection);
            if (conflict is not null)
            {
                conflicts.Add(conflict);
            }

            if (merge is not null)
            {
                merges.Add(merge);
            }
        }

        return new OverlapAnalysis(conflicts, merges, visibleGeneration);
    }

    private async Task PersistDriftBlockedConflictsAsync(
        Guid versionId,
        IReadOnlyList<(int LayerId, long ObjectId)> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }

        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        var layers = new int[keys.Count];
        var objectIds = new long[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            layers[i] = keys[i].LayerId;
            objectIds[i] = keys[i].ObjectId;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO honua.version_conflicts
                (version_id, layer_id, objectid, conflict_type, status,
                 base_attributes, default_attributes, version_attributes,
                 base_geometry_wkt, default_geometry_wkt, version_geometry_wkt)
            SELECT ve.version_id, ve.layer_id, ve.objectid, @type, 0,
                   ve.base_attributes, f.attributes, ve.attributes,
                   ST_AsText(ve.base_geometry), ST_AsText(f.geometry), ST_AsText(ve.geometry)
            FROM honua.version_edits ve
            LEFT JOIN {featuresTable} f
              ON f.layer_id = ve.layer_id AND f.objectid = ve.objectid
            JOIN unnest(@layers::int[], @oids::bigint[]) AS drifted(layer_id, objectid)
              ON drifted.layer_id = ve.layer_id AND drifted.objectid = ve.objectid
            WHERE ve.version_id = @version
              AND NOT EXISTS (
                  SELECT 1 FROM honua.version_conflicts pending
                  WHERE pending.version_id = ve.version_id
                    AND pending.layer_id = ve.layer_id
                    AND pending.objectid = ve.objectid
                    AND pending.status = 0)
            """, connection);
        command.Parameters.AddWithValue("type", (short)ReplicaConflictType.Attribute);
        command.Parameters.AddWithValue("version", versionId);
        command.Parameters.Add(new NpgsqlParameter("layers", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
        {
            Value = layers,
        });
        command.Parameters.Add(new NpgsqlParameter("oids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint)
        {
            Value = objectIds,
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyFieldMergeAsync(Guid versionId, FieldMerge merge, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Build the JSON patch of DEFAULT's changed fields and merge it onto the overlay attributes with
        // the JSONB concat operator (||) — overlay keys win for any non-changed field, DEFAULT's changed
        // fields are layered in. A field DEFAULT removed is rendered as a JSON null. A DEFAULT-only
        // geometry change is copied from the live row.
        //
        // Rebase the overlay's captured base image onto the live DEFAULT row in the SAME statement —
        // even for convergent edits where no attribute/geometry patch needs to be copied —
        // while verifying that live DEFAULT still matches the reconciled snapshot so concurrent DEFAULT
        // edits are never silently clobbered.
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        var hasAttrPatch = merge.DefaultChangedFields.Count > 0;
        var sql = BuildFieldMergeUpdateSql(featuresTable, hasAttrPatch, merge.MergeDefaultGeometry);

        await using var command = new NpgsqlCommand(sql, connection);
        if (hasAttrPatch)
        {
            command.Parameters.AddWithValue("patch", BuildMergePatchJson(merge.DefaultChangedFields, merge.DefaultFields));
        }

        command.Parameters.AddWithValue("version", versionId);
        command.Parameters.AddWithValue("layer", merge.LayerId);
        command.Parameters.AddWithValue("objectid", merge.ObjectId);
        command.Parameters.Add(new NpgsqlParameter("expected_default_attrs", NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = (object?)merge.DefaultAttributesJson ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("expected_default_geom", NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = (object?)merge.DefaultGeometryWkt ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildFieldMergeUpdateSql(string featuresTable, bool hasAttrPatch, bool mergeDefaultGeometry)
    {
        var attrClause = hasAttrPatch
            ? "attributes = COALESCE(ve.attributes, '{}'::jsonb) || @patch::jsonb, "
            : string.Empty;
        var geometryClause = mergeDefaultGeometry ? ", geometry = f.geometry" : string.Empty;

        return "UPDATE honua.version_edits ve " +
            "SET " + attrClause +
            "base_attributes = f.attributes, base_geometry = f.geometry, modified_at = now()" +
            geometryClause + " " +
            "FROM " + featuresTable + " f " +
            "WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid " +
            "AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid " +
            "AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb " +
            "AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom";
    }

    private async Task<bool> TryAutoResolveAsync(
        Guid versionId,
        OverlapConflict conflict,
        VersionReconcilePolicy policy,
        CancellationToken cancellationToken)
    {
        var side = policy switch
        {
            VersionReconcilePolicy.VersionWins => VersionConflictResolutionChoice.TakeVersion,
            VersionReconcilePolicy.DefaultWins => VersionConflictResolutionChoice.TakeDefault,
            VersionReconcilePolicy.LastWriteWins => await ResolveLastWriteWinsSideAsync(versionId, conflict, cancellationToken).ConfigureAwait(false),
            _ => (VersionConflictResolutionChoice?)null,
        };

        if (side is null)
        {
            return false;
        }

        await ApplyResolutionToOverlayAsync(
                versionId,
                conflict.LayerId,
                conflict.ObjectId,
                side.Value,
                conflict.DefaultAttributesJson,
                conflict.DefaultGeometryWkt,
                cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private async Task<VersionConflictResolutionChoice> ResolveLastWriteWinsSideAsync(
        Guid versionId,
        OverlapConflict conflict,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT
                COALESCE((SELECT MAX(generation) FROM honua.feature_changes
                          WHERE version_id = @version AND layer_id = @layer AND objectid = @objectid), 0) AS branch_gen,
                COALESCE((SELECT MAX(generation) FROM honua.feature_changes
                          WHERE version_id IS NULL AND layer_id = @layer AND objectid = @objectid), 0) AS default_gen
            """, connection);
        command.Parameters.AddWithValue("version", versionId);
        command.Parameters.AddWithValue("layer", conflict.LayerId);
        command.Parameters.AddWithValue("objectid", conflict.ObjectId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var branchGen = reader.GetInt64(0);
        var defaultGen = reader.GetInt64(1);

        // The branch wins ties: an explicit branch edit is the more recent intentional change.
        return branchGen >= defaultGen
            ? VersionConflictResolutionChoice.TakeVersion
            : VersionConflictResolutionChoice.TakeDefault;
    }

    private async Task<bool> ApplyManualResolutionAsync(
        Guid versionId,
        VersionConflictResolution resolution,
        CancellationToken cancellationToken)
    {
        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var __ = transaction;

        string? expectedDefaultAttrs;
        string? expectedDefaultGeom;
        await using (var markCommand = new NpgsqlCommand("""
            UPDATE honua.version_conflicts
            SET status = 1, resolution_choice = @choice, resolved_at = now()
            WHERE version_id = @version AND layer_id = @layer AND objectid = @objectid AND status = 0
            RETURNING default_attributes::text, default_geometry_wkt
            """, connection, transaction))
        {
            markCommand.Parameters.AddWithValue("choice", (short)resolution.Choice);
            markCommand.Parameters.AddWithValue("version", versionId);
            markCommand.Parameters.AddWithValue("layer", resolution.LayerId);
            markCommand.Parameters.AddWithValue("objectid", resolution.ObjectId);
            await using var reader = await markCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            expectedDefaultAttrs = reader.IsDBNull(0) ? null : reader.GetString(0);
            expectedDefaultGeom = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var target = new OverlayResolutionTarget(
            versionId, resolution.LayerId, resolution.ObjectId,
            resolution.Choice, expectedDefaultAttrs, expectedDefaultGeom);
        await ApplyResolutionInTransactionAsync(target, (connection, transaction), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private readonly record struct OverlayResolutionTarget(
        Guid VersionId,
        int LayerId,
        long ObjectId,
        VersionConflictResolutionChoice Choice,
        string? ExpectedDefaultAttributesJson,
        string? ExpectedDefaultGeometryWkt);

    private async Task ApplyResolutionToOverlayAsync(
        Guid versionId,
        int layerId,
        long objectId,
        VersionConflictResolutionChoice choice,
        string? expectedDefaultAttributesJson,
        string? expectedDefaultGeometryWkt,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var target = new OverlayResolutionTarget(
            versionId, layerId, objectId, choice, expectedDefaultAttributesJson, expectedDefaultGeometryWkt);
        await ApplyResolutionInTransactionAsync(target, (connection, null), cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyResolutionInTransactionAsync(
        OverlayResolutionTarget target,
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) db,
        CancellationToken cancellationToken)
    {
        var featuresTable = DatabaseSchema.GetFeaturesTableName(_schemaName);
        if (target.Choice == VersionConflictResolutionChoice.TakeVersion)
        {
            await ApplyTakeVersionAsync(featuresTable, target, db, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (target.Choice == VersionConflictResolutionChoice.TakeDefault)
        {
            await ApplyTakeDefaultAsync(featuresTable, target, db, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ApplyTakeBaseAsync(featuresTable, target, db, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyTakeVersionAsync(
        string featuresTable,
        OverlayResolutionTarget target,
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) db,
        CancellationToken cancellationToken)
    {
        var defaultExisted = target.ExpectedDefaultAttributesJson is not null
            || target.ExpectedDefaultGeometryWkt is not null;
        if (defaultExisted)
        {
            // Rebase Update (2), DeleteUpdate (3), and DuplicateInsert (1 -> 2) onto DEFAULT only when
            // live DEFAULT still matches the reconciled snapshot; otherwise leave base_* stale for post drift.
            var sql = BuildTakeVersionRebaseSql(featuresTable);
            await ExecuteResolutionCommandAsync(sql, target, db, cancellationToken).ConfigureAwait(false);
            return;
        }

        // DEFAULT deleted the row (UpdateDelete): promote the branch update to an insert when DEFAULT
        // is still absent so post recreates the feature instead of wedging forever.
        var promoteSql = $"""
            UPDATE honua.version_edits ve
            SET operation = 1, modified_at = now()
            WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
              AND ve.operation = 2
              AND NOT EXISTS (
                  SELECT 1 FROM {featuresTable} f
                  WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
            """;
        await ExecuteResolutionCommandAsync(promoteSql, target, db, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyTakeDefaultAsync(
        string featuresTable,
        OverlayResolutionTarget target,
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) db,
        CancellationToken cancellationToken)
    {
        var defaultExisted = target.ExpectedDefaultAttributesJson is not null
            || target.ExpectedDefaultGeometryWkt is not null;
        var sql = defaultExisted
            ? $"""
                UPDATE honua.version_edits ve
                SET operation = 2, geometry = f.geometry, attributes = f.attributes,
                    base_geometry = f.geometry, base_attributes = f.attributes, modified_at = now()
                FROM {featuresTable} f
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid
                  AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb
                  AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom
                """
            : $"""
                DELETE FROM honua.version_edits ve
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND NOT EXISTS (
                      SELECT 1 FROM {featuresTable} f
                      WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
                """;
        await ExecuteResolutionCommandAsync(sql, target, db, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyTakeBaseAsync(
        string featuresTable,
        OverlayResolutionTarget target,
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) db,
        CancellationToken cancellationToken)
    {
        var defaultExisted = target.ExpectedDefaultAttributesJson is not null
            || target.ExpectedDefaultGeometryWkt is not null;
        var sql = defaultExisted
            ? $"""
                UPDATE honua.version_edits ve
                SET operation = 2,
                    geometry = ve.base_geometry,
                    attributes = ve.base_attributes,
                    base_geometry = f.geometry,
                    base_attributes = f.attributes,
                    modified_at = now()
                FROM {featuresTable} f
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid
                  AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb
                  AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom
                """
            : $"""
                UPDATE honua.version_edits ve
                SET operation = 1,
                    geometry = ve.base_geometry,
                    attributes = ve.base_attributes,
                    modified_at = now()
                WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
                  AND NOT EXISTS (
                      SELECT 1 FROM {featuresTable} f
                      WHERE f.layer_id = ve.layer_id AND f.objectid = ve.objectid)
                """;
        await ExecuteResolutionCommandAsync(sql, target, db, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteResolutionCommandAsync(
        string sql,
        OverlayResolutionTarget target,
        (NpgsqlConnection Connection, NpgsqlTransaction? Transaction) db,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, db.Connection, db.Transaction);
        command.Parameters.AddWithValue("version", target.VersionId);
        command.Parameters.AddWithValue("layer", target.LayerId);
        command.Parameters.AddWithValue("objectid", target.ObjectId);
        if (sql.Contains("@expected_default_attrs", StringComparison.Ordinal))
        {
            command.Parameters.Add(new NpgsqlParameter("expected_default_attrs", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = (object?)target.ExpectedDefaultAttributesJson ?? DBNull.Value
            });
            command.Parameters.Add(new NpgsqlParameter("expected_default_geom", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = (object?)target.ExpectedDefaultGeometryWkt ?? DBNull.Value
            });
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistConflictsAndAdvanceAsync(
        Guid versionId,
        IReadOnlyCollection<VersionReconcileConflict> conflicts,
        long? advanceToGeneration,
        CancellationToken cancellationToken)
    {
        var (txConnection, dbTransaction) = await _connectionProvider
            .OpenTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using var _ = txConnection;
        var connection = txConnection.RequireNpgsqlConnection();
        var transaction = (NpgsqlTransaction)dbTransaction;
        await using var __ = transaction;

        await using (var clear = new NpgsqlCommand(
            "DELETE FROM honua.version_conflicts WHERE version_id = @version AND status = 0", connection)
        { Transaction = transaction })
        {
            clear.Parameters.AddWithValue("version", versionId);
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var conflict in conflicts)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO honua.version_conflicts
                    (version_id, layer_id, objectid, conflict_type, status,
                     base_attributes, default_attributes, version_attributes,
                     base_geometry_wkt, default_geometry_wkt, version_geometry_wkt, field_diffs)
                VALUES (@version, @layer, @objectid, @type, 0,
                        @base_attrs::jsonb, @default_attrs::jsonb, @version_attrs::jsonb,
                        @base_geom, @default_geom, @version_geom, @field_diffs::jsonb)
                """, connection)
            { Transaction = transaction };
            insert.Parameters.AddWithValue("version", versionId);
            insert.Parameters.AddWithValue("layer", conflict.LayerId);
            insert.Parameters.AddWithValue("objectid", conflict.ObjectId);
            insert.Parameters.AddWithValue("type", (short)conflict.ConflictType);
            insert.Parameters.AddWithValue("base_attrs", (object?)conflict.BaseAttributesJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("default_attrs", (object?)conflict.DefaultAttributesJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("version_attrs", (object?)conflict.VersionAttributesJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("base_geom", (object?)conflict.BaseGeometryWkt ?? DBNull.Value);
            insert.Parameters.AddWithValue("default_geom", (object?)conflict.DefaultGeometryWkt ?? DBNull.Value);
            insert.Parameters.AddWithValue("version_geom", (object?)conflict.VersionGeometryWkt ?? DBNull.Value);
            var fieldDiffsJson = conflict.FieldDiffs.IsDefaultOrEmpty
                ? null
                : JsonSerializer.Serialize(conflict.FieldDiffs.ToArray(), VersionConflictJson.FieldDiffArray);
            insert.Parameters.AddWithValue("field_diffs", (object?)fieldDiffsJson ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (advanceToGeneration is { } generation)
        {
            await using var advance = new NpgsqlCommand(
                "UPDATE honua.gdb_versions SET common_ancestor_gen = @gen, modified_at = now() WHERE version_id = @id",
                connection)
            { Transaction = transaction };
            advance.Parameters.AddWithValue("gen", generation);
            advance.Parameters.AddWithValue("id", versionId);
            await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CountPendingConflictsAsync(Guid versionId, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM honua.version_conflicts WHERE version_id = @version AND status = 0", connection);
        command.Parameters.AddWithValue("version", versionId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long count ? (int)count : 0;
    }

    private async Task AdvanceCommonAncestorAsync(Guid versionId, long generation, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET common_ancestor_gen = @gen, modified_at = now() WHERE version_id = @id",
            connection);
        command.Parameters.AddWithValue("gen", generation);
        command.Parameters.AddWithValue("id", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ResetVersionStateIfOwnedAsync(
        Guid versionId,
        VersionState expectedState,
        CancellationToken lockLostToken)
    {
        // Never overwrite another holder's state after our lease was lost.
        if (lockLostToken.IsCancellationRequested)
        {
            return;
        }

        // Restore with CancellationToken.None so caller cancellation cannot wedge the version.
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = @active, modified_at = now() WHERE version_id = @id AND state = @expected",
            connection);
        command.Parameters.AddWithValue("active", (short)VersionState.Active);
        command.Parameters.AddWithValue("id", versionId);
        command.Parameters.AddWithValue("expected", (short)expectedState);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SetVersionStateAsync(Guid versionId, VersionState state, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET state = @state, modified_at = now() WHERE version_id = @id", connection);
        command.Parameters.AddWithValue("state", (short)state);
        command.Parameters.AddWithValue("id", versionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Field-level diff helpers --------------------------------------------------------------

    private static ImmutableDictionary<string, JsonElement> ParseAttributes(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
        {
            return ImmutableDictionary<string, JsonElement>.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(attributesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ImmutableDictionary<string, JsonElement>.Empty;
            }

            var builder = ImmutableDictionary.CreateBuilder<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                builder[property.Name] = property.Value.Clone();
            }

            return builder.ToImmutable();
        }
        catch (JsonException)
        {
            return ImmutableDictionary<string, JsonElement>.Empty;
        }
    }

    // The repeatable-read analysis snapshot reads the committed prefix; advance it first.
    private async Task AdvancePrefixAsync(CancellationToken cancellationToken)
    {
        await using var publisher = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        _ = await FeatureChangePrefix.SettleAsync(publisher, cancellationToken).ConfigureAwait(false);
    }

    private static HashSet<string> ChangedFields(
        ImmutableDictionary<string, JsonElement> baseFields,
        ImmutableDictionary<string, JsonElement> targetFields)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in baseFields.Keys.Union(targetFields.Keys, StringComparer.Ordinal))
        {
            // hasBase/hasTarget are independent lookups (added/removed/changed keys are all possible
            // since key is drawn from the union of both key sets); not a tautology despite the analyzer note.
            var hasBase = baseFields.TryGetValue(key, out var baseValue);
            var hasTarget = targetFields.TryGetValue(key, out var targetValue);
            if (hasBase != hasTarget || !ElementsEqual(baseValue, targetValue))
            {
                changed.Add(key);
            }
        }

        return changed;
    }

    private static bool ElementsEqual(JsonElement left, JsonElement right)
        => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);

    private static ImmutableArray<VersionConflictFieldDiff> BuildFieldDiffs(
        string[] fields,
        ImmutableDictionary<string, JsonElement> baseFields,
        ImmutableDictionary<string, JsonElement> defaultFields,
        ImmutableDictionary<string, JsonElement> versionFields)
    {
        if (fields.Length == 0)
        {
            return ImmutableArray<VersionConflictFieldDiff>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<VersionConflictFieldDiff>(fields.Length);
        foreach (var name in fields.OrderBy(n => n, StringComparer.Ordinal))
        {
            builder.Add(new VersionConflictFieldDiff(
                name,
                Render(baseFields, name),
                Render(defaultFields, name),
                Render(versionFields, name)));
        }

        return builder.ToImmutable();
    }

    private static string? Render(ImmutableDictionary<string, JsonElement> fields, string name)
        => fields.TryGetValue(name, out var value) ? value.GetRawText() : null;

    private static string BuildMergePatchJson(
        IReadOnlyCollection<string> changedFields,
        ImmutableDictionary<string, JsonElement> defaultFields)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var field in changedFields)
            {
                writer.WritePropertyName(field);
                if (defaultFields.TryGetValue(field, out var value))
                {
                    value.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static ImmutableArray<VersionConflictFieldDiff> DeserializeFieldDiffs(string? fieldDiffsJson)
    {
        if (string.IsNullOrWhiteSpace(fieldDiffsJson))
        {
            return ImmutableArray<VersionConflictFieldDiff>.Empty;
        }

        var array = JsonSerializer.Deserialize(fieldDiffsJson, VersionConflictJson.FieldDiffArray);
        return array is null or { Length: 0 }
            ? ImmutableArray<VersionConflictFieldDiff>.Empty
            : ImmutableArray.Create(array);
    }

    internal static string BuildTakeVersionRebaseSql(string featuresTable) => $"""
        UPDATE honua.version_edits ve
        SET operation = CASE WHEN ve.operation = 1 THEN 2 ELSE ve.operation END,
            base_geometry = f.geometry, base_attributes = f.attributes, modified_at = now()
        FROM {featuresTable} f
        WHERE ve.version_id = @version AND ve.layer_id = @layer AND ve.objectid = @objectid
          AND f.layer_id = ve.layer_id AND f.objectid = ve.objectid
          AND ve.operation IN (1, 2, 3)
          AND f.attributes IS NOT DISTINCT FROM @expected_default_attrs::jsonb
          AND ST_AsText(f.geometry) IS NOT DISTINCT FROM @expected_default_geom
        """;

    // ---- Internal analysis types ---------------------------------------------------------------

    private sealed record OverlapAnalysis(
        IReadOnlyList<OverlapConflict> Conflicts,
        IReadOnlyList<FieldMerge> AutoMerges,
        long VisibleGeneration);

    internal sealed record OverlapConflict(
        int LayerId,
        long ObjectId,
        ReplicaConflictType ConflictType,
        string? BaseAttributesJson,
        string? DefaultAttributesJson,
        string? VersionAttributesJson,
        string? BaseGeometryWkt,
        string? DefaultGeometryWkt,
        string? VersionGeometryWkt,
        ImmutableArray<VersionConflictFieldDiff> FieldDiffs)
    {
        public VersionReconcileConflict ToReport() => new(
            LayerId,
            ObjectId,
            ConflictType,
            BaseAttributesJson,
            DefaultAttributesJson,
            VersionAttributesJson,
            BaseGeometryWkt,
            DefaultGeometryWkt,
            VersionGeometryWkt,
            FieldDiffs);
    }

    internal sealed record FieldMerge(
        int LayerId,
        long ObjectId,
        IReadOnlyCollection<string> DefaultChangedFields,
        ImmutableDictionary<string, JsonElement> DefaultFields,
        bool MergeDefaultGeometry,
        string? DefaultAttributesJson,
        string? DefaultGeometryWkt);
}
