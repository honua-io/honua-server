// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    // Every statement of a post uses this one predicate, so a row is checked, replayed and cleared or left alone as a whole.
    private const string PostedRowsSql =
        "(@post_layers IS NULL OR (ve.layer_id, ve.objectid) IN (SELECT * FROM unnest(@post_layers, @post_object_ids)))";

    private readonly record struct PostScope(Guid VersionId, VersionPostRowsRequest? Rows);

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

    public Task<VersionPostResult> PostAsync(Guid versionId, CancellationToken cancellationToken = default)
        => PostScopeAsync(new PostScope(versionId, Rows: null), cancellationToken);

    public Task<VersionPostResult> PostRowsAsync(VersionPostRowsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.Rows);
        return PostScopeAsync(new PostScope(request.VersionId, request), cancellationToken);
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
    private static async Task<PostedRows> ResolvePostedRowsAsync(
        SessionTx ctx,
        PostScope scope,
        CancellationToken cancellationToken)
    {
        if (scope.Rows is not { } request)
        {
            return new PostedRows(scope.VersionId, LayerIds: null, ObjectIds: null);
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

        return new PostedRows(scope.VersionId, [.. layerIds], [.. objectIds]);
    }
}
