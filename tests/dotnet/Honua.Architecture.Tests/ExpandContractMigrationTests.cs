// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Migrations;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class ExpandContractMigrationTests
{
    private const string BaselineMigration = "src/Honua.Server/Migrations/001_Initial.sql";
    private const string NewMigration = "src/Honua.Server/Migrations/900_New.sql";

    private static readonly string[] _migrationRoots = ["src/Honua.Server/Migrations", "src/Honua.Db/Postgres/Migrations"];
    private static readonly ExpandContractMigrationRule _rule = new(new HashSet<string> { "src/Honua.Server/Migrations/001" });

    [ArchitectureTest]
    public void MigrationsAfterTheBaseline_AreExpandStepsOrMarkedContractSteps()
    {
        var root = ArchitectureTestHelpers.FindProjectRoot(Directory.GetCurrentDirectory());
        var baseline = File.ReadAllLines(Path.Join(root, "eng", "schema", "expand-contract-baseline.txt")).ToHashSet(StringComparer.Ordinal);
        var migrations = _migrationRoots
            .SelectMany(directory => Directory.EnumerateFiles(Path.Join(root, directory), "*.sql"))
            .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);
        baseline.Should().NotBeEmpty().And.BeSubsetOf(migrations.Keys.Select(ExpandContractMigrationRule.BaselineEntry));

        new ExpandContractMigrationRule(baseline).FindViolations(migrations).Should().BeEmpty(
            "the previous release must keep working on the new schema (docs/adr/0093-two-step-schema-migrations.md). " +
            $"Ship the additive half now, and the removal in a later release marked '{MigrationContractStep.MarkerConvention}'");
    }

    [ArchitectureTest]
    public void UpgradeFloor_IsTheNewestServerMigrationInTheExpandContractBaseline()
    {
        const string serverMigrations = ExpandContractMigrationRule.ServerMigrations;
        var schema = Path.Join(ArchitectureTestHelpers.FindProjectRoot(Directory.GetCurrentDirectory()), "eng", "schema");
        var newestBaselineNumber = File.ReadAllLines(Path.Join(schema, "expand-contract-baseline.txt"))
            .Where(entry => entry.StartsWith(serverMigrations, StringComparison.Ordinal))
            .Max(entry => int.Parse(entry[serverMigrations.Length..], CultureInfo.InvariantCulture));
        using var releasedSchemas = JsonDocument.Parse(File.ReadAllText(Path.Join(schema, "released-schemas.v1.json")));

        var floor = releasedSchemas.RootElement.GetProperty("upgradeFloor").GetProperty("migration").GetString()!;

        MigrationReaderCompatibility.ReadSchemaNumber(floor).Should().Be(newestBaselineNumber,
            "upgrades are supported from the schema where the two-step rule begins");
        File.Exists(Path.Join(schema, "..", "..", serverMigrations, floor["Honua.Server.Migrations.".Length..]))
            .Should().BeTrue($"{floor} must be a shipped server migration");
    }

    [Theory]
    [InlineData("DROP TABLE honua.layers;", "drop-table")]
    [InlineData("DROP INDEX honua.ix_layers;", "drop-index")]
    [InlineData("ALTER TABLE honua.layers DROP COLUMN legacy;", "drop-column")]
    [InlineData("ALTER TABLE honua.layers DROP legacy;", "drop-other-object")]
    [InlineData("ALTER TABLE honua.layers DROP CONSTRAINT ck_kind;", "drop-other-object")]
    [InlineData("ALTER TABLE honua.layers RENAME TO datasets;", "rename-table")]
    [InlineData("ALTER TABLE honua.layers RENAME COLUMN a TO b;", "rename-column")]
    [InlineData("ALTER TABLE honua.layers RENAME a TO b;", "rename-column")]
    [InlineData("ALTER TABLE honua.layers RENAME CONSTRAINT a TO b;", "rename-constraint")]
    [InlineData("ALTER TABLE honua.layers ALTER COLUMN name TYPE varchar(10);", "alter-column-type")]
    [InlineData("ALTER TABLE honua.layers ALTER name SET DATA TYPE varchar(10);", "alter-column-type")]
    [InlineData("ALTER TABLE honua.layers ALTER name SET NOT NULL;", "set-not-null")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN kind text NOT NULL;", "add-required-column-without-default")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN a text, ADD b text DEFAULT NULL NOT NULL;", "add-required-column-without-default")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN a numeric(4, 2) NOT NULL;", "add-required-column-without-default")]
    [InlineData("ALTER TABLE honua.layers ADD CONSTRAINT ck CHECK (length(name) < 10);", "constrain-existing-columns")]
    [InlineData("CREATE UNIQUE INDEX ux ON honua.layers (name);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN n text, ADD CONSTRAINT ck CHECK (name <> 'dup' OR n IS NOT NULL);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.maps ADD COLUMN slug text; ALTER TABLE honua.layers ADD UNIQUE (slug);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN n int DEFAULT 0; CREATE UNIQUE INDEX ux ON honua.layers (name, n);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN n int; CREATE UNIQUE INDEX ux ON honua.layers (name) WHERE n IS NULL;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN a text NOT NULL CHECK (a <> 'default value');", "add-required-column-without-default")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN a text DEFAULT 'http://x--y', ADD COLUMN b text NOT NULL;", "add-required-column-without-default")]
    [InlineData("ALTER DOMAIN honua.slug ADD CONSTRAINT short CHECK (length(VALUE) < 9);", "constrain-domain")]
    [InlineData("ALTER TABLE honua.layers ADD CONSTRAINT nn NOT NULL name;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text, ADD CONSTRAINT ck CHECK (x IS NOT NULL) NOT VALID;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean; ALTER TABLE honua.layers ADD CHECK (enabled IS TRUE) NOT VALID;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (enabled IS FALSE);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text CHECK (x IS DISTINCT FROM NULL);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (COALESCE(enabled, false));", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (NOT (enabled IS NULL));", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (NOT enabled IS NULL);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK ((enabled IS NULL OR enabled IS TRUE) IS FALSE);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (enabled IS NOT DISTINCT FROM true);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text CHECK (x IS NOT NULL);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text; CREATE UNIQUE INDEX ux ON honua.layers (name, COALESCE(x, ''));", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text; CREATE UNIQUE INDEX ux ON honua.layers ((x IS NULL));", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN c int NOT NULL DEFAULT 0 UNIQUE;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN f boolean CHECK (name <> 'dup');", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN k bigint, ADD PRIMARY KEY (k);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text, ADD CHECK ((x IS NULL OR name = x) AND name <> 'dup');", "constrain-existing-columns")]
    [InlineData("CREATE TABLE archive.layers (id int); ALTER TABLE honua.layers ADD UNIQUE (name);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN note text CHECK (note IS NOT NULL OR id > 0);", "constrain-existing-columns")]
    [InlineData("ALTER DOMAIN honua.slug SET NOT NULL;", "constrain-domain")]
    [InlineData("DO $$ BEGIN EXECUTE 'ALTER TABLE honua.layers ' || 'ADD CONSTRAINT ck CHECK (name IS NOT NULL)'; END $$;", "constrain-existing-columns")]
    [InlineData("DO $$ BEGIN EXECUTE 'DROP TABLE honua.layers'; END $$;", "drop-table")]
    [InlineData("DO $$ BEGIN ALTER TABLE honua.layers ADD kind text NOT NULL; END $$;", "add-required-column-without-default")]
    [InlineData("-- honua:compatibility-review reason=reviewed\nDROP TABLE honua.layers;", "drop-table")]
    [InlineData("-- honua:contract-completes migration=\nDROP TABLE honua.layers;", "drop-table")]
    [InlineData("-- honua:migration-phase contract\nSELECT 1;", "declared-contract-phase")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int REFERENCES honua.layers (id));", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int, FOREIGN KEY (layer_id) REFERENCES honua.layers (id));", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int REFERENCES honua.layers (id) ON DELETE RESTRICT);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int NOT NULL REFERENCES honua.layers (id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int NOT NULL CHECK (layer_id > 0) REFERENCES honua.layers (id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int NOT NULL, FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int NOT NULL, CONSTRAINT fk_layer FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, tenant_id int NOT NULL, layer_id int, FOREIGN KEY (tenant_id, layer_id) REFERENCES honua.layers (tenant_id, id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, tenant_id int NOT NULL, layer_id int, FOREIGN KEY (tenant_id, layer_id) REFERENCES honua.layers (tenant_id, id) ON DELETE SET NULL (tenant_id, layer_id));", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int, layer_id int, PRIMARY KEY (id, layer_id), FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE layer_notes ADD COLUMN layer_id int, ADD CONSTRAINT fk_layers FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL;", "constrain-existing-columns")]
    [InlineData("ALTER TABLE layer_notes ADD COLUMN layer_id int REFERENCES honua.layers (id);", "constrain-existing-columns")]
    [InlineData("ALTER TABLE layer_notes ADD COLUMN layer_id int, ADD CONSTRAINT fk_layers FOREIGN KEY (layer_id) REFERENCES honua.layers (id);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int); ALTER TABLE layer_notes ADD CONSTRAINT fk FOREIGN KEY (layer_id) REFERENCES honua.layers (id);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY); ALTER TABLE layer_notes ADD COLUMN layer_id int REFERENCES honua.layers (id);", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int NOT NULL); ALTER TABLE layer_notes ADD FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL;", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY); ALTER TABLE layer_notes ADD COLUMN layer_id int REFERENCES honua.layers (id) ON DELETE SET NULL NOT NULL;", "constrain-existing-columns")]
    [InlineData("CREATE TABLE layer_notes (id int PRIMARY KEY, layer_id int REFERENCES honua.layers (id) ON DELETE SET NULL); ALTER TABLE layer_notes ALTER COLUMN layer_id SET NOT NULL;", "constrain-existing-columns")]
    [InlineData("CREATE TEMP TABLE layers (id int); ALTER TABLE layers ADD CONSTRAINT ck CHECK (name IS NOT NULL);", "constrain-existing-columns")]
    [InlineData("CREATE TEMPORARY TABLE layers (id int); CREATE UNIQUE INDEX ux ON layers (name);", "constrain-existing-columns")]
    public void Rule_UnmarkedDestructiveOrNarrowingChange_IsRejected(string sql, string violation)
        => _rule.FindViolations(NewMigration, sql).Should().Contain(violation);

    [Theory]
    [InlineData("CREATE TABLE IF NOT EXISTS $HonuaSchema$.layers (id int); ALTER TABLE $HonuaSchema$.layers ADD CONSTRAINT ck CHECK (name IS NOT NULL);")]
    [InlineData("CREATE TABLE IF NOT EXISTS $HonuaSchema$.layers (id int); CREATE UNIQUE INDEX ux ON $HonuaSchema$.layers (name);")]
    public void Rule_CreateTableIfNotExistsOnExistingTable_DoesNotExemptNarrowing(string sql)
    {
        var existing = new MigrationSchemaObjects { Tables = { "honua.layers" } };
        _rule.FindViolations(NewMigration, sql, existing).Should().Contain("constrain-existing-columns");
    }

    [Theory]
    [InlineData("CREATE TABLE $HonuaSchema$.layers (id int, slug text);", "")]
    [InlineData("CREATE TABLE $HonuaSchema$.layers (id int);", "ALTER TABLE honua.layers ADD COLUMN IF NOT EXISTS slug text;")]
    [InlineData("CREATE TABLE $HonuaSchema$.layers (id int);", "ALTER TABLE honua.layers ADD note text, ADD Slug text;")]
    public void Rule_AddColumnIfNotExistsOnExistingColumn_DoesNotExemptNarrowing(string create, string alter)
        => _rule.FindViolations(new Dictionary<string, string>
        {
            ["src/Honua.Server/Migrations/800_Layers.sql"] = create,
            ["src/Honua.Server/Migrations/801_LayerSlug.sql"] = alter,
            [NewMigration] = "ALTER TABLE honua.layers ADD COLUMN IF NOT EXISTS slug text; CREATE UNIQUE INDEX ux ON honua.layers (slug);",
        }).Should().Equal($"{NewMigration}: constrain-existing-columns");

    [Theory]
    [InlineData("src/Honua.Server/Migrations/800_Layers.sql")]
    [InlineData("src/Honua.Server/Migrations/900_Layers.sql")]
    public void Rule_ProviderMigrationAfterAServerMigration_SeesItsTables(string serverMigration)
    {
        const string providerMigration = "src/Honua.Db/Postgres/Migrations/900_New.sql";
        _rule.FindViolations(new Dictionary<string, string>
        {
            [providerMigration] = "CREATE TABLE IF NOT EXISTS $HonuaSchema$.layers (id int); CREATE UNIQUE INDEX ux ON honua.layers (name);",
            [serverMigration] = "CREATE TABLE $HonuaSchema$.layers (id int, name text);",
        }).Should().Equal($"{providerMigration}: constrain-existing-columns");
    }

    [Fact]
    public void Rule_AddColumnIfNotExistsOnNewColumn_IsAccepted()
        => _rule.FindViolations(new Dictionary<string, string>
        {
            ["src/Honua.Server/Migrations/800_Layers.sql"] = "CREATE TABLE $HonuaSchema$.layers (id int); CREATE TABLE $HonuaSchema$.maps (id int, slug text);",
            [NewMigration] = "ALTER TABLE honua.layers ADD COLUMN IF NOT EXISTS slug text; CREATE UNIQUE INDEX ux ON honua.layers (slug);",
        }).Should().BeEmpty();

    [Theory]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, layer_id bigint); ALTER TABLE layer_notes ADD CONSTRAINT fk FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE CASCADE;")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, layer_id bigint); ALTER TABLE layer_notes ADD CONSTRAINT fk FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL;")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY); ALTER TABLE layer_notes ADD COLUMN IF NOT EXISTS layer_id bigint REFERENCES honua.layers (id) ON DELETE SET NULL;")]
    [InlineData("CREATE TABLE parents (id bigint PRIMARY KEY); CREATE TABLE children (id bigint PRIMARY KEY, parent_id bigint); ALTER TABLE children ADD FOREIGN KEY (parent_id) REFERENCES parents (id);")]
    [InlineData("CREATE TABLE notes (id bigint PRIMARY KEY, body text NOT NULL); CREATE UNIQUE INDEX ux ON notes (body);")]
    [InlineData("CREATE TABLE IF NOT EXISTS $HonuaSchema$.new_notes (id bigint PRIMARY KEY, code text NOT NULL); CREATE UNIQUE INDEX ux ON $HonuaSchema$.new_notes (code);")]
    [InlineData("CREATE TABLE parents (id bigint PRIMARY KEY); CREATE TABLE children (id bigint PRIMARY KEY, parent_id bigint REFERENCES parents (id));")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, layer_id bigint REFERENCES honua.layers (id) ON DELETE CASCADE);")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, layer_id bigint REFERENCES honua.layers (id) ON DELETE SET NULL);")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, layer_id bigint, FOREIGN KEY (layer_id) REFERENCES honua.layers (id) ON DELETE SET NULL);")]
    [InlineData("CREATE TABLE layer_notes (id bigint PRIMARY KEY, tenant_id bigint NOT NULL, layer_id bigint, FOREIGN KEY (tenant_id, layer_id) REFERENCES honua.layers (tenant_id, id) ON DELETE SET NULL (layer_id));")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN IF NOT EXISTS note text;")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN revision bigint NOT NULL DEFAULT 0;")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN revision bigint, ADD CONSTRAINT ck CHECK (revision >= 0);")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN slug text; CREATE UNIQUE INDEX ux ON honua.layers (slug);")]
    [InlineData("ALTER TABLE honua.layers ALTER COLUMN note DROP NOT NULL;")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN state text NOT NULL DEFAULT 'open'; ALTER TABLE honua.layers ADD CONSTRAINT ck CHECK (lower(state) IN ('open', 'shut'));")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN kind text DEFAULT 'a' NOT NULL;")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN p uuid NOT NULL DEFAULT gen_random_uuid(); CREATE UNIQUE INDEX ux ON honua.layers (p);")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN k bigint GENERATED ALWAYS AS IDENTITY UNIQUE;")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text; CREATE UNIQUE INDEX ux ON $HonuaSchema$.layers (lower(x) DESC NULLS LAST);")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x text CHECK (x::double precision > 0 AND CAST(x AS integer) BETWEEN 1 AND 9 AND honua.is_fine(x));")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN x interval, ADD CHECK (x > interval '0');")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN low int, ADD COLUMN high int CHECK ((low IS NULL) = (high IS NULL) AND (low IS NULL OR (name IS NOT NULL AND low <= high)));")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN enabled boolean CHECK (enabled IS NULL OR enabled IS TRUE);")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN a int, ADD COLUMN b int, ADD CHECK ((a IS NULL AND b IS NULL) OR (a IS NOT NULL AND b IS NOT NULL));")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN state text DEFAULT 'open' CHECK (state IS NOT NULL);")]
    [InlineData("ALTER TABLE honua.layers ADD COLUMN notified_at timestamptz, ADD COLUMN sent_at timestamptz CHECK ((notified_at IS NULL) = (sent_at IS NULL));")]
    [InlineData("COMMENT ON TABLE honua.layers IS 'ALTER TABLE honua.layers RENAME a TO b';")]
    [InlineData("CREATE INDEX ix ON honua.layers (name); -- replaces DROP TABLE honua.layers")]
    public void Rule_ExpandStep_IsAccepted(string sql)
        => _rule.FindViolations(NewMigration, sql).Should().BeEmpty();

    [Fact]
    public void Rule_ContractStepNamingItsExpandMigration_IsAccepted()
        => _rule.FindViolations(NewMigration,
            "-- honua:contract-completes migration=800_AddTitle.sql\nALTER TABLE honua.layers DROP COLUMN legacy;").Should().BeEmpty();

    [Theory]
    [InlineData("-- honua:reader-incompatible reason=older servers misread it\nCREATE TABLE t (id int);")]
    [InlineData("-- honua:contract-completes migration=800_AddTitle.sql\n-- honua:reader-compatible-from schema=900\nSELECT 1;")]
    public void Rule_MigrationThatExcludesEarlierServers_IsRejected(string sql)
        => _rule.FindViolations(NewMigration, sql).Should().ContainSingle().Which.Should().Contain("honua:reader-");

    [Fact]
    public void Rule_BaselineMigration_IsNotJudged()
        => _rule.FindViolations(BaselineMigration, "DROP TABLE honua.layers;").Should().BeEmpty();
}
