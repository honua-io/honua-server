// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresVersionManager
{
    private const string ConflictSridSql = """
        COALESCE((SELECT NULLIF(ST_SRID(COALESCE(ve.geometry, ve.base_geometry)), 0)
                  FROM honua.version_edits ve
                  WHERE ve.version_id = vc.version_id AND ve.layer_id = vc.layer_id AND ve.objectid = vc.objectid), 4326)
        """;

    private static readonly string[] ConflictImages = ["base", "default", "version"];

    public async Task<IReadOnlyList<VersionReconcileConflict>> GetPendingConflictsAsync(
        Guid versionId,
        IReadOnlyCollection<int>? layerIds = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readLayerIds = layerIds is null
            ? await LoadPendingConflictLayerIdsAsync(connection, versionId, cancellationToken).ConfigureAwait(false)
            : layerIds.Distinct().ToArray();
        if (readLayerIds.Length == 0)
        {
            return [];
        }

        var filters = await ResolveLayerFiltersAsync(readLayerIds, cancellationToken).ConfigureAwait(false);
        await using var command = BuildPendingConflictsCommand(connection, (versionId, readLayerIds), filters);
        var results = new List<VersionReconcileConflict>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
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
                FieldDiffs: DeserializeFieldDiffs(reader.IsDBNull(9) ? null : reader.GetString(9))));
        }

        return results;
    }

    private static async Task<int[]> LoadPendingConflictLayerIdsAsync(
        NpgsqlConnection connection,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT DISTINCT layer_id FROM honua.version_conflicts WHERE version_id = $1 AND status = 0", connection);
        command.Parameters.AddWithValue(versionId);
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt32(0));
        }

        return [.. ids];
    }

    [RequiresPublishedLayerScope]
    private async Task<Dictionary<int, SqlFragment?>> ResolveLayerFiltersAsync(
        IEnumerable<int> layerIds,
        CancellationToken cancellationToken)
    {
        var filters = new Dictionary<int, SqlFragment?>();
        foreach (var layerId in layerIds.Distinct())
        {
            filters[layerId] = _readSecurity is null
                ? null
                : await _readSecurity.ResolveEnforcedSqlFilterAsync(layerId, cancellationToken).ConfigureAwait(false);
        }

        return filters;
    }

    // Each stored image is shown only where the caller may see a row in that state, as for version differences. The
    // field comparison quotes all three images, so it is shown only when none of them is withheld.
    private static NpgsqlCommand BuildPendingConflictsCommand(
        NpgsqlConnection connection,
        (Guid VersionId, int[] LayerIds) scope,
        Dictionary<int, SqlFragment?> filters)
    {
        var parameters = new List<object> { scope.VersionId, scope.LayerIds };
        var visible = ConflictImages.Select(image => $"({BuildConflictImageVisibleSql(filters, image, parameters)}) AS {image}_visible");
        var sql = $"""
            WITH scored AS (
                SELECT vc.*, {string.Join(", ", visible)}
                FROM honua.version_conflicts vc
                WHERE vc.version_id = $1 AND vc.status = 0 AND vc.layer_id = ANY($2)
            )
            SELECT layer_id, objectid, conflict_type,
                   CASE WHEN base_visible THEN base_attributes::text END,
                   CASE WHEN default_visible THEN default_attributes::text END,
                   CASE WHEN version_visible THEN version_attributes::text END,
                   CASE WHEN base_visible THEN base_geometry_wkt END,
                   CASE WHEN default_visible THEN default_geometry_wkt END,
                   CASE WHEN version_visible THEN version_geometry_wkt END,
                   CASE WHEN {AllStoredImagesVisibleSql} THEN field_diffs::text END
            FROM scored
            WHERE base_visible OR default_visible OR version_visible
            ORDER BY layer_id, objectid
            """;
        var command = new NpgsqlCommand(sql, connection);
        BindPositionalParameters(command, parameters);
        return command;
    }

    private static readonly string AllStoredImagesVisibleSql = string.Join(
        " AND ", ConflictImages.Select(image => $"({image}_visible OR NOT ({StoredImageExistsSql(image)}))"));

    private static string StoredImageExistsSql(string image)
        => $"{image}_attributes IS NOT NULL OR {image}_geometry_wkt IS NOT NULL";

    private static string BuildConflictImageVisibleSql(
        Dictionary<int, SqlFragment?> filters,
        string image,
        List<object> parameters)
    {
        var row = new VersionOverlayRlsSql.RowImage(
            "vc", $"ST_GeomFromText(vc.{image}_geometry_wkt, {ConflictSridSql})", $"vc.{image}_attributes")
        {
            CreatedAt = "vc.detected_at",
            UpdatedAt = "vc.detected_at",
        };
        var branches = new List<string>(filters.Count);
        foreach (var (layerId, filter) in filters)
        {
            var layer = layerId.ToString(CultureInfo.InvariantCulture);
            var predicate = filter is null ? "TRUE" : VersionOverlayRlsSql.BuildPredicateExpression(filter, row, parameters);
            branches.Add($"WHEN vc.layer_id = {layer} THEN ({predicate})");
        }

        return $"({StoredImageExistsSql("vc." + image)}) AND CASE {string.Join(' ', branches)} ELSE FALSE END";
    }

    private static string BuildAnyStoredImageHiddenSql(string[] visibleColumns)
        => $"""
            WITH scored AS (
                SELECT vc.*, {string.Join(", ", visibleColumns)}
                FROM honua.version_conflicts vc
                JOIN unnest($2, $3) AS requested(layer_id, objectid)
                  ON requested.layer_id = vc.layer_id AND requested.objectid = vc.objectid
                WHERE vc.version_id = $1 AND vc.status = 0
            )
            SELECT EXISTS (SELECT 1 FROM scored WHERE NOT ({AllStoredImagesVisibleSql}))
            """;

    // A resolution writes one of the three images over the caller's branch, so the caller must be allowed all of them.
    [RequiresPublishedLayerScope]
    private async Task EnsureConflictsWritableAsync(
        Guid versionId,
        IReadOnlyList<VersionConflictResolution> resolutions,
        CancellationToken cancellationToken)
    {
        if (_readSecurity is null || resolutions.Count == 0)
        {
            return;
        }

        var filters = await ResolveLayerFiltersAsync(
            resolutions.Select(static resolution => resolution.LayerId), cancellationToken).ConfigureAwait(false);
        var restricted = resolutions.Where(resolution => filters[resolution.LayerId] is not null).ToArray();
        if (restricted.Length == 0)
        {
            return;
        }

        var parameters = new List<object>
        {
            versionId,
            restricted.Select(static resolution => resolution.LayerId).ToArray(),
            restricted.Select(static resolution => resolution.ObjectId).ToArray(),
        };
        var visible = ConflictImages.Select(image => $"({BuildConflictImageVisibleSql(filters, image, parameters)}) AS {image}_visible").ToArray();
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(BuildAnyStoredImageHiddenSql(visible), connection);
        BindPositionalParameters(command, parameters);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            throw new ResourceAccessDeniedException();
        }
    }
}
