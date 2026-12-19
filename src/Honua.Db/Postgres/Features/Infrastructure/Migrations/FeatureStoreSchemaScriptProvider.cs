// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using DbUp.Engine.Transactions;
using Honua.Core.Features.Infrastructure.Migrations;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

// Historical server migrations created, indexed, triggered, and pruned the shared
// features table without a schema qualifier (or in public). Their embedded SQL hashes
// remain immutable, so bind those references into the canonical honua schema here.
internal sealed class FeatureStoreSchemaScriptProvider(IScriptProvider source) : IScriptProvider
{
    internal const string InitialSchemaSuffix = ".001_CreateHonuaSchema.sql";
    internal const string ReplicationDurabilitySuffix = ".012_AddReplicationDurability.sql";
    internal const string PerformanceIndexesSuffix = ".018_AddPerformanceIndexes.sql";
    internal const string ChangeLogBackfillSuffix = ".061_BackfillChangeLogBaseline.sql";
    internal const string RemoveUnusedIndexesSuffix = ".183_RemoveUnusedFeatureIndexes.sql";

    public IEnumerable<SqlScript> GetScripts(IConnectionManager connectionManager)
        => source.GetScripts(connectionManager).Select(Render);

    internal static SqlScript Render(SqlScript script)
    {
        var rendered = script.Name switch
        {
            var name when name.EndsWith(InitialSchemaSuffix, StringComparison.Ordinal) => RenderInitialSchema(script.Contents),
            var name when name.EndsWith(ReplicationDurabilitySuffix, StringComparison.Ordinal) => RenderReplicationDurability(script),
            var name when name.EndsWith(PerformanceIndexesSuffix, StringComparison.Ordinal) => RenderPerformanceIndexes(script.Contents),
            var name when name.EndsWith(ChangeLogBackfillSuffix, StringComparison.Ordinal) => script.Contents.Replace(
                "FROM features f",
                "FROM honua.features f",
                StringComparison.Ordinal),
            var name when name.EndsWith(RemoveUnusedIndexesSuffix, StringComparison.Ordinal) => script.Contents.Replace(
                "INDEX IF EXISTS public.idx_features_",
                "INDEX IF EXISTS honua.idx_features_",
                StringComparison.Ordinal),
            _ => null
        };

        return rendered is null ? script : new SqlScript(script.Name, rendered, script.SqlScriptOptions);
    }

    private static string RenderInitialSchema(string contents)
        => contents
            .Replace("TABLE IF NOT EXISTS features (", "TABLE IF NOT EXISTS honua.features (", StringComparison.Ordinal)
            .Replace("ON features(", "ON honua.features(", StringComparison.Ordinal)
            .Replace("ON features USING ", "ON honua.features USING ", StringComparison.Ordinal)
            .Replace("COMMENT ON TABLE features IS ", "COMMENT ON TABLE honua.features IS ", StringComparison.Ordinal)
            .Replace("COMMENT ON COLUMN features.attributes IS ", "COMMENT ON COLUMN honua.features.attributes IS ", StringComparison.Ordinal);

    private static string RenderReplicationDurability(SqlScript script)
    {
        var contents = script.Contents
            .Replace("ON features;", "ON honua.features;", StringComparison.Ordinal)
            .Replace("AFTER INSERT OR UPDATE OR DELETE ON features", "AFTER INSERT OR UPDATE OR DELETE ON honua.features", StringComparison.Ordinal);

        // Binding the trigger target changes the frozen script's hash. Carry its existing review
        // into the rendered script only after validating the original exact bytes;
        // an altered historical resource must still fail the safety guard.
        if (MigrationSafetyClassifier.Classify(script.Name, script.Contents).Classification ==
            MigrationSafetyClassification.ContractAnnotated)
        {
            contents += "\n-- honua:compatibility-review reason=Preserve reviewed replication trigger migration bound to honua.features\n";
        }

        return contents;
    }

    // Migration 018 predates pg_stat_statements 1.8. An extension can lag its server
    // after an upgrade, so bind to its actual columns and schema inside the existing
    // conditional EXECUTE while keeping the public slow-query view unchanged.
    private const string StatementStatisticsSource = """
        FROM ' || (
            SELECT pg_catalog.format(
                '(SELECT query, calls, rows, shared_blks_hit, shared_blks_read, %s FROM %I.pg_stat_statements) AS stats',
                CASE WHEN a.attname = 'mean_exec_time' THEN
                    'total_exec_time AS total_time, mean_exec_time AS mean_time, stddev_exec_time AS stddev_time'
                ELSE 'total_time, mean_time, stddev_time' END,
                n.nspname)
            FROM pg_catalog.pg_extension e
            JOIN pg_catalog.pg_namespace n ON n.oid = e.extnamespace
            JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = 'pg_stat_statements'
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND NOT a.attisdropped
            WHERE e.extname = 'pg_stat_statements' AND a.attname IN ('mean_time', 'mean_exec_time')
        ) || '
        """;

    private static string RenderPerformanceIndexes(string contents)
        => contents
            .Replace("ON features ", "ON honua.features ", StringComparison.Ordinal)
            .Replace("FROM pg_stat_statements", StatementStatisticsSource, StringComparison.Ordinal)
            .Replace("ANALYZE features;", "ANALYZE honua.features;", StringComparison.Ordinal)
            .Replace("COMMENT ON INDEX idx_features_", "COMMENT ON INDEX honua.idx_features_", StringComparison.Ordinal);
}
