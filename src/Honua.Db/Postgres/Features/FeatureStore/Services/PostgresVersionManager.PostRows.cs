// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    // Every statement of a post uses this one predicate, so a row is checked, replayed and cleared or left alone as a whole.
    private const string PostedRowsSql =
        "(@post_layers IS NULL OR (ve.layer_id, ve.objectid) IN (SELECT * FROM unnest(@post_layers, @post_object_ids)))";

    private readonly record struct PostScope(Guid VersionId, VersionPostRowsRequest? Rows)
    {
        // The layers that restrict which rows the caller may write.
        public IReadOnlyDictionary<int, SqlFragment> WriteFilters { get; init; } = new Dictionary<int, SqlFragment>();
    }

    private readonly record struct PostedRows(Guid VersionId, int[]? LayerIds, long[]? ObjectIds)
    {
        public void AddTo(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("version", VersionId);
            command.Parameters.AddWithValue(
                "post_layers", NpgsqlDbType.Array | NpgsqlDbType.Integer, (object?)LayerIds ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "post_object_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, (object?)ObjectIds ?? DBNull.Value);
        }
    }

    private readonly record struct PostedRowsCheck(PostedRows Rows, IReadOnlyDictionary<int, SqlFragment> WriteFilters);

    public Task<VersionPostResult> PostAsync(Guid versionId, CancellationToken cancellationToken = default)
        => PostScopeAsync(new PostScope(versionId, Rows: null), cancellationToken);

    [RequiresPublishedLayerScope]
    public async Task<VersionPostResult> PostRowsAsync(VersionPostRowsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.Rows);
        var writeFilters = await ResolveWriteFiltersAsync([.. request.Rows], cancellationToken).ConfigureAwait(false);
        return await PostScopeAsync(
            new PostScope(request.VersionId, request) { WriteFilters = writeFilters }, cancellationToken).ConfigureAwait(false);
    }

    private Task<VersionPostResult> PostScopeAsync(PostScope scope, CancellationToken cancellationToken)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        return RunUnderVersionLockAsync(
            scope.VersionId,
            (token, lockLost) => PostUnderLockAsync(scope, (token, lockLost)),
            cancellationToken);
    }

    // Public object ids are matched to branch rows inside the post transaction; a named row without a branch edit is skipped.
    private async Task<PostedRows> ResolvePostedRowsAsync(
        SessionTx ctx,
        PostScope scope,
        CancellationToken cancellationToken)
    {
        if (scope.Rows is not { } request)
        {
            var fullPost = new PostedRows(scope.VersionId, LayerIds: null, ObjectIds: null);
            var writeFilters = await ResolveFullPostWriteFiltersAsync(ctx, cancellationToken).ConfigureAwait(false);
            await EnsurePostedRowsWritableAsync(ctx, new PostedRowsCheck(fullPost, writeFilters), cancellationToken).ConfigureAwait(false);
            return fullPost;
        }

        var layerIds = new List<int>(request.Rows.Count);
        var objectIds = new List<long>(request.Rows.Count);
        foreach (var row in request.Rows.Distinct())
        {
            var storageObjectId = await ResolveBranchStorageObjectIdAsync(
                (ctx, request.PublicObjectIdFieldsByLayer), row, cancellationToken).ConfigureAwait(false);
            if (storageObjectId is { } objectId)
            {
                layerIds.Add(row.LayerId);
                objectIds.Add(objectId);
            }
        }

        var postedRows = new PostedRows(scope.VersionId, [.. layerIds], [.. objectIds]);
        await EnsurePostedRowsWritableAsync(ctx, new PostedRowsCheck(postedRows, scope.WriteFilters), cancellationToken).ConfigureAwait(false);
        return postedRows;
    }

    private async Task<IReadOnlyDictionary<int, SqlFragment>> ResolveFullPostWriteFiltersAsync(
        SessionTx ctx,
        CancellationToken cancellationToken)
    {
        if (_readSecurity is null)
        {
            return new Dictionary<int, SqlFragment>();
        }

        var layerIds = await LoadOverlayLayerIdsAsync(ctx.Transaction, ctx.VersionId, cancellationToken).ConfigureAwait(false);
        var filters = new Dictionary<int, SqlFragment>(layerIds.Length);
        foreach (var layerId in layerIds)
        {
            var filter = await _readSecurity
                .ResolveEnforcedSqlFilterForOnlyLayerAsync(layerId, cancellationToken)
                .ConfigureAwait(false);
            if (filter is not null)
            {
                filters[layerId] = filter;
            }
        }

        return filters;
    }

    // A post writes the branch row over the DEFAULT row, so the caller must be allowed both.
    private static async Task EnsurePostedRowsWritableAsync(
        SessionTx ctx,
        PostedRowsCheck check,
        CancellationToken cancellationToken)
    {
        var (rows, writeFilters) = check;
        if (writeFilters.Count == 0)
        {
            return;
        }

        var parameters = rows.LayerIds is null
            ? new List<object> { rows.VersionId }
            : new List<object> { rows.VersionId, rows.LayerIds, rows.ObjectIds! };
        var postedJoin = rows.LayerIds is null
            ? string.Empty
            : """
              JOIN unnest($2, $3) AS posted(layer_id, objectid)
                ON posted.layer_id = ve.layer_id AND posted.objectid = ve.objectid
              """;
        var writable = writeFilters.Select(entry => string.Create(
            CultureInfo.InvariantCulture, $"WHEN {entry.Key} THEN {BuildPostedRowWritableSql(entry.Value, parameters)}"));
        var sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM honua.version_edits ve
                {postedJoin}
                WHERE ve.version_id = $1 AND NOT (CASE ve.layer_id {string.Join(' ', writable)} ELSE TRUE END))
            """;
        await using var command = new NpgsqlCommand(sql, ctx.Connection, ctx.Transaction);
        BindPositionalParameters(command, parameters);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            throw new ResourceAccessDeniedException();
        }
    }

    private static string BuildPostedRowWritableSql(SqlFragment filter, List<object> parameters)
    {
        var current = VersionOverlayRlsSql.BuildPredicateExpression(filter, OverlayImageKind.Current, parameters);
        var replaced = VersionOverlayRlsSql.BuildPredicateExpression(filter, OverlayImageKind.Base, parameters);
        return $"""
            ((ve.operation = 3 OR {current})
             AND (ve.operation = 1
                  OR (ve.operation = 3 AND ve.base_geometry IS NULL AND ve.base_attributes IS NULL)
                  OR {replaced}))
            """;
    }
}
