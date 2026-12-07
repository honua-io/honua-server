// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using DbUp.Engine.Transactions;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureStoreSchemaScriptProviderTests
{
    [Fact]
    public void Render_InitialSchemaMigration_BindsFeaturesAndIndexesToHonuaSchema()
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS features (
                objectid BIGSERIAL PRIMARY KEY,
                layer_id INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_features_layer_id ON features(layer_id);
            CREATE INDEX IF NOT EXISTS idx_features_geometry ON features USING GIST(geometry);
            COMMENT ON TABLE features IS 'Shared managed features';
            COMMENT ON COLUMN features.attributes IS 'Feature attributes';
            """;

        var rendered = FeatureStoreSchemaScriptProvider.Render(
            new SqlScript("Honua.Server.Migrations.001_CreateHonuaSchema.sql", sql));

        rendered.Contents.Should().Contain("CREATE TABLE IF NOT EXISTS honua.features (");
        rendered.Contents.Should().Contain("ON honua.features(layer_id);");
        rendered.Contents.Should().Contain("ON honua.features USING GIST(geometry);");
        rendered.Contents.Should().Contain("COMMENT ON TABLE honua.features IS ");
        rendered.Contents.Should().Contain("COMMENT ON COLUMN honua.features.attributes IS ");
        rendered.Contents.Should().NotContain("CREATE TABLE IF NOT EXISTS features (");
    }

    [Fact]
    public void Render_ReplicationDurabilityMigration_PreservesContractReviewForExactFrozenBytes()
    {
        var sql = ReadServerMigration("012_AddReplicationDurability.sql");
        var original = new SqlScript("Honua.Server.Migrations.012_AddReplicationDurability.sql", sql);
        MigrationSafetyClassifier.Classify(original.Name, original.Contents).Classification
            .Should().Be(MigrationSafetyClassification.ContractAnnotated);

        var rendered = FeatureStoreSchemaScriptProvider.Render(original);

        rendered.Contents.Should().Contain("DROP TRIGGER IF EXISTS trigger_track_feature_changes ON honua.features;");
        rendered.Contents.Should().Contain("AFTER INSERT OR UPDATE OR DELETE ON honua.features");
        rendered.Contents.Should().NotContain("ON features;");
        MigrationSafetyClassifier.Classify(rendered.Name, rendered.Contents).Classification
            .Should().Be(MigrationSafetyClassification.ContractAnnotated);
    }

    [Fact]
    public void Render_AlteredReplicationDurabilityMigration_DoesNotGrantReviewToUnrecognizedBytes()
    {
        var sql = ReadServerMigration("012_AddReplicationDurability.sql") + "\nDROP TABLE honua.services;";
        var tampered = new SqlScript("Honua.Server.Migrations.012_AddReplicationDurability.sql", sql);

        var rendered = FeatureStoreSchemaScriptProvider.Render(tampered);

        MigrationSafetyClassifier.Classify(rendered.Name, rendered.Contents).Classification
            .Should().Be(MigrationSafetyClassification.ContractUnannotated);
    }

    [Fact]
    public void Render_PerformanceIndexesBackfillAndUnusedIndexRemoval_BindToHonuaSchema()
    {
        var perf = FeatureStoreSchemaScriptProvider.Render(new SqlScript(
            "Honua.Server.Migrations.018_AddPerformanceIndexes.sql",
            """
            CREATE INDEX IF NOT EXISTS idx_features_layer_objectid ON features (layer_id, objectid);
            ANALYZE features;
            COMMENT ON INDEX idx_features_layer_objectid IS 'Composite index';
            """));
        var backfill = FeatureStoreSchemaScriptProvider.Render(new SqlScript(
            "Honua.Server.Migrations.061_BackfillChangeLogBaseline.sql",
            "SELECT 1 FROM features f WHERE f.layer_id = 1;"));
        var remove = FeatureStoreSchemaScriptProvider.Render(new SqlScript(
            "Honua.Server.Migrations.183_RemoveUnusedFeatureIndexes.sql",
            """
            -- honua:compatibility-review reason=removes only optional feature indexes
            DROP INDEX IF EXISTS public.idx_features_attributes_gin;
            """));

        perf.Contents.Should().Contain("ON honua.features (layer_id, objectid);")
            .And.Contain("ANALYZE honua.features;")
            .And.Contain("COMMENT ON INDEX honua.idx_features_layer_objectid IS ");
        backfill.Contents.Should().Contain("FROM honua.features f");
        remove.Contents.Should().Contain("DROP INDEX IF EXISTS honua.idx_features_attributes_gin;")
            .And.NotContain("public.idx_features_");
        MigrationSafetyClassifier.Classify(remove.Name, remove.Contents).Classification
            .Should().Be(MigrationSafetyClassification.ContractAnnotated);
    }

    [Fact]
    public void GetScripts_LeavesUnrelatedScriptsUntouched()
    {
        var unrelated = new SqlScript("Honua.Server.Migrations.002_Unrelated.sql", "SELECT 1 FROM features f;");
        var provider = new FeatureStoreSchemaScriptProvider(new StubScriptProvider([unrelated]));

        var scripts = provider.GetScripts(null!).ToList();

        scripts.Should().ContainSingle().Which.Contents.Should().Be(unrelated.Contents);
    }

    private static string ReadServerMigration(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        var path = Path.Join(
            directory?.FullName ?? throw new InvalidOperationException("Repository root not found."),
            "src", "Honua.Server", "Migrations", fileName);
        return File.ReadAllText(path);
    }

    private sealed class StubScriptProvider(IEnumerable<SqlScript> scripts) : IScriptProvider
    {
        public IEnumerable<SqlScript> GetScripts(IConnectionManager connectionManager) => scripts;
    }
}
