// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal enum OverlayImageKind
{
    Current,
    Base,
}

internal static class VersionOverlayRlsSql
{
    internal static string BuildPredicateExpression(
        SqlFragment filter,
        OverlayImageKind image,
        List<object> parameters)
    {
        var paramIndex = parameters.Count + 1;
        var predicate = FeatureQueryBuilder.ConvertNamedParametersToPositional(filter.Sql, ref paramIndex);
        foreach (var value in filter.Parameters)
        {
            parameters.Add(value ?? DBNull.Value);
        }

        var geomCol = image == OverlayImageKind.Current ? "ve.geometry" : "ve.base_geometry";
        var attrCol = image == OverlayImageKind.Current ? "ve.attributes" : "ve.base_attributes";
        return $$"""
            EXISTS (
                SELECT 1
                FROM (
                    SELECT ve.objectid AS objectid,
                           ve.layer_id AS layer_id,
                           {{geomCol}} AS geometry,
                           COALESCE({{attrCol}}, '{}'::jsonb) AS attributes,
                           ve.created_at AS created_at,
                           ve.modified_at AS updated_at
                ) AS snapshot
                WHERE ({{predicate}})
            )
            """;
    }

    internal static async Task<bool> MatchesImageAsync(
        OverlayRlsCheck check,
        OverlayRlsPredicate target,
        CancellationToken cancellationToken)
    {
        var parameters = new List<object> { check.VersionId, check.LayerId, check.ObjectId };
        var existsSql = BuildPredicateExpression(target.Filter, target.Image, parameters);
        var sql = $"""
            SELECT COALESCE((
                SELECT {existsSql}
                FROM honua.version_edits ve
                WHERE ve.version_id = $1 AND ve.layer_id = $2 AND ve.objectid = $3
            ), false)
            """;

        await using var command = new NpgsqlCommand(sql, check.Connection, check.Transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(FeatureDataAccess.NormalizeParameterValue(parameter));
        }

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    internal readonly record struct OverlayRlsPredicate(SqlFragment Filter, OverlayImageKind Image);

    internal readonly record struct OverlayRlsCheck
    {
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required Guid VersionId { get; init; }
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
    }
}
