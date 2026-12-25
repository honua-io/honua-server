// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class RuntimeDdlGovernanceTests
{
    private static readonly string[] _geodesicTemporaryFunctions =
    [
        "pg_temp.honua_geodesic_line",
        "pg_temp.honua_geodesic_polygon",
        "pg_temp.honua_geodesic_segmentize",
    ];

    private static readonly IReadOnlyDictionary<string, RuntimeDdlOwner> _allowlist =
        new Dictionary<string, RuntimeDdlOwner>(StringComparer.Ordinal)
        {
            ["src/Honua.Db/Postgres.Shared/Features/Infrastructure/PostgresDatabaseCompatibilityChecker.cs"] =
                new(RuntimeDdlCategory.ExtensionBootstrap, 1, "PostgresDatabaseCompatibilityChecker runs one idempotent CREATE EXTENSION IF NOT EXISTS postgis in the startup preflight, which precedes the migrations, so a fresh database that ships the PostGIS packages can boot (#6488). It creates no Honua table or schema; migration 043 issues the same statement."),
            ["src/Honua.Db/Postgres/Features/GeometryService/PostgresGeometryOperationService.cs"] =
                new(RuntimeDdlCategory.SessionTemporaryFunction, 3, "PostgresGeometryOperationService owns three fixed-name pg_temp geodesic helpers on its leased connection; pool reset or session termination discards them. No persistent schema is modified."),
            ["src/Honua.Db/Postgres/Features/FileImport/StreamingFileImportService.FreshStaging.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 11, "Create-only import creates and drops only its uniquely named, verified-owned staging table. Promotion renames that staging table, key, indexes and sequence to a fresh target inside the transaction; it never changes core schema or customer tables (#7607). A failed or empty import drops the target it created in that run, inside a transaction, only after the import-owned check and a relation-oid match (#10168)."),
            ["src/Honua.Db/Postgres/Features/FileImport/PostgresServerJobArtifactImportLedger.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "PostgresServerJobArtifactImportLedger drops only a server-owned, unreferenced staged import table inside the discard transaction after checking layers, storage bindings, and the import-owned table comment (#7632)."),
            ["src/Honua.Db/Postgres/Features/FileImport/StreamingFileImportService.GeometryMetadata.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "StreamingFileImportService changes only its fixed-name inferred geometry-type constraint on import-owned tables. Replace and staged append finalize it in their commit transaction; direct upsert reconciles it on completion or interruption. It never changes core schema or customer constraints (#6847)."),
            ["src/Honua.Db/Postgres/Features/FileImport/PostgresImportedTableDeletionService.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "PostgresImportedTableDeletionService drops only a table the import registry records under its current relation, in a schema publishing accepts, under the import session lock and only when no Layer reads, copies or views it; DROP TABLE RESTRICT refuses any other dependent object."),
            ["src/Honua.Db/Postgres/Features/Admin/PostgreSqlLayerPublishingService.PublicationCopy.cs"] =
                new(RuntimeDdlCategory.GeometryFamilyView, 2, "A publish that fails after its row copy committed drops the global-id index it built for its reserved layer id and the marker-named per-type view it created, each only when no layer row names that id or view."),
            ["src/Honua.Db/Postgres/Features/FileImport/ImportKeyField.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "ImportKeyFields drops only the import's own fixed-name upsert key index on an import-owned table, inside the import transaction, when a Dataset's key field is set for the first time; the index is rebuilt over the new key in the same transaction. A replacement renames the key index of its staging table after the swap. It never changes core schema or tables the importer does not own."),
            ["src/Honua.Db/Postgres/Features/FileImport/ImportAppendColumnFit.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "ImportAppendColumnFit widens whole-number columns of an import-owned table to double precision inside the staged append's transaction, only when every existing and appended value stays exact; its geometry-family views are dropped and recreated around the change. It never changes core schema or tables the importer does not own."),
            ["src/Honua.Db/Postgres/Features/FileImport/ReplaceImportFieldDrift.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "ReplaceImportFieldDrift retypes drifted columns on the import's own staging table inside the replace transaction before promotion, only when every stored value converts losslessly to the published field type. It never changes core schema or tables the importer does not own."),
            ["src/Honua.Db/Postgres/Features/Migration/ImportSourceScopes.cs"] =
                new(RuntimeDdlCategory.ExternalSinkTarget, 1, "ImportSourceScopes creates the table that records which remote collection filled each imported table. It lives in the import target schema, which the caller chooses and the migrations do not manage."),
            ["src/Honua.Db/Postgres/Features/Migration/OgcWfsImportService.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 7, "OgcWfsImportService owns atomic staging promotion and rollback/drop cleanup for its generated target table."),
            ["src/Honua.Db/Postgres/Features/Migration/GeoservicesImportService.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 6, "GeoservicesImportService owns the generated target index and the replacement swap (drop the prior target, rename the job-scoped staging table and its derived index, key and sequence) inside its import transaction; rollback discards the staging table (#4600)."),
            ["src/Honua.Db/Postgres/Features/Migration/GeoservicesImportService.ImportSteps.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "GeoservicesImportService creates its generated import table, or job-scoped staging table, and schema inside the import transaction; rollback is the cleanup."),
            ["src/Honua.Db/Postgres/Features/Infrastructure/GeometryFamilyViews.cs"] =
                new(RuntimeDdlCategory.GeometryFamilyView, 2, "GeometryFamilyViews owns the marker-commented per-geometry-type views over a mixed source table: created in the layer publish transaction, and dropped and recreated around an import's table swap inside that import's transaction. Views without the marker are never touched."),
            ["src/Honua.Db/Postgres/Features/Migration/PostgresMigrationCatalogWriter.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "PostgresMigrationCatalogWriter creates the schema that holds feature copies."),
            ["src/Honua.Db/Postgres/Features/Migration/PostgresMigrationCatalogWriter.FeatureCopy.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "PostgresMigrationCatalogWriter creates a feature copy inside its copy transaction, where rollback discards it, and drops a copy it recorded when the copy cannot be published."),
            ["src/Honua.Db/Postgres/Features/Migration/PostgresMigrationCatalogWriter.FeatureCopySequences.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 1, "PostgresMigrationCatalogWriter gives each serial key of a table it has just created in the copy transaction an identity sequence of its own; rollback discards it."),
            ["src/Honua.Db/Postgres/Features/Geoprocessing/PostgresHonuaLayerSink.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "PostgresHonuaLayerSink creates the commit-receipt table and its schema inside the load transaction, so the receipt and the rows it describes share one atomic commit."),
            ["src/Honua.Db/Postgres/Features/Geoprocessing/LayerSinkTableCreation.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "LayerSinkTableCreation creates a missing sink destination table and its schema inside the load transaction and marks it import-owned; rollback is the cleanup."),
            ["src/Honua.Db/Postgres/Features/Geoprocessing/PostgresFeatureLayerCopyService.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 2, "PostgresFeatureLayerCopyService owns transactional creation of its unique gp_copy output table and bounded catalog/table compensation when publication fails."),
            ["src/Honua.Geocoding/Features/Geocoding/ReferenceDataImport/GeocoderReferenceDataImportService.cs"] =
                new(RuntimeDdlCategory.GeneratedImportTarget, 3, "GeocoderReferenceDataImportService owns its replaceable reference-data target and indexes."),
            ["src/Honua.Db/Postgres/Features/Migration/PostgresOgcApiFeaturesCollectionSink.cs"] =
                new(RuntimeDdlCategory.ExternalSinkTarget, 5, "PostgresOgcApiFeaturesCollectionSink owns its destination schema/table. The two CREATE replacement literals select collision-refusing creation after the transactional ownership check; they do not broaden the target scope."),
            ["src/Honua.Geoprocessing/Core/Features/Geoprocessing/Execution/ExternalPostgisSinkExecutor.cs"] =
                new(RuntimeDdlCategory.ExternalSinkTarget, 3, "ExternalPostgisSinkExecutor owns the transaction that creates the caller-selected external sink table and its batch receipts table."),
            ["src/Honua.Io/Features/Export/Writers/GeoPackageExportWriter.cs"] =
                new(RuntimeDdlCategory.ExportArtifact, 4, "GeoPackageExportWriter owns and disposes the standalone export artifact."),
            ["src/Honua.Routing/Features/Routing/Providers/NetworkTopologyShadowTopologyBuilder.cs"] =
                new(RuntimeDdlCategory.RoutingShadow, 12, "NetworkTopologyShadowTopologyBuilder owns attempt-scoped shadow tables, their indexes (including the geography index that nearest-vertex snapping reads) and failure cleanup."),
            ["src/Honua.Routing/Features/Routing/Providers/PostgresNetworkTopologyRebuildStore.cs"] =
                new(RuntimeDdlCategory.RoutingShadow, 2, "PostgresNetworkTopologyRebuildStore owns terminal cleanup of attempt-scoped shadow tables."),
            ["src/Honua.Routing/Features/Routing/Providers/PostgresNetworkTopologyPromotionStore.cs"] =
                new(RuntimeDdlCategory.RoutingShadow, 2, "PostgresNetworkTopologyPromotionStore owns trigger suspension/re-enable in the promotion transaction."),
            ["src/Honua.Db/Postgres/Features/AuditLog/PostgresAuditLogRetentionPruner.cs"] =
                new(RuntimeDdlCategory.RetentionMaintenance, 2, "PostgresAuditLogRetentionPruner owns rule suspension/re-enable in its audited retention transaction."),
            ["src/Honua.Db/DuckDB/Features/Infrastructure/DuckDBExternalSourceSql.cs"] =
                new(RuntimeDdlCategory.SessionTemporaryView, 1, "DuckDBExternalSourceSql owns one connection-scoped CREATE OR REPLACE TEMP VIEW over read_parquet for a configured external layer. Replacing the view stays on that DuckDB connection; no Honua core schema is modified."),
            ["src/Honua.Routing/Features/Routing/Providers/PgRoutingProvider.cs"] =
                new(RuntimeDdlCategory.SessionTemporaryTable, 1, "PgRoutingProvider owns one session-local pg_temp.honua_blocked_edges table for the current solve's barrier gids. Pool reset discards it; no persistent schema is modified (#6158)."),
        };

    [ArchitectureTest]
    public void ProductionRuntimeDdl_ShouldBeLimitedToExplicitlyOwnedNonCoreTargets()
    {
        var projectRoot = FindProjectRoot(Directory.GetCurrentDirectory());
        var sourceRoot = Path.Join(projectRoot, "src");
        var observed = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Select(path => new
            {
                Path = Path.GetRelativePath(projectRoot, path).Replace('\\', '/'),
                Count = CountRuntimeDdlStrings(path),
            })
            .Where(entry => entry.Count > 0)
            .OrderBy(entry => entry.Path, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Path, entry => entry.Count, StringComparer.Ordinal);

        var allowed = _allowlist
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Key, entry => entry.Value.ExpectedOccurrenceCount, StringComparer.Ordinal);
        observed.Should().Equal(
            allowed,
            "every production runtime DDL occurrence must be registered with a bounded category and transactional/cleanup owner; core-schema DDL belongs only in numbered SQL migrations");

        _allowlist.Values.Should().OnlyContain(
            entry => Enum.IsDefined(entry.Category) &&
                     entry.ExpectedOccurrenceCount > 0 &&
                     !string.IsNullOrWhiteSpace(entry.Owner),
            "every runtime DDL exception must name its permitted category, positive occurrence count, and transactional/cleanup owner");
    }

    [ArchitectureTest]
    public void GeodesicHelpers_ShouldRemainFixedNameSessionTemporaryFunctions()
    {
        var projectRoot = FindProjectRoot(Directory.GetCurrentDirectory());
        var path = Path.Join(projectRoot, "src", "Honua.Db", "Postgres", "Features", "GeometryService", "PostgresGeometryOperationService.cs");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
        var functions = tree.GetRoot().DescendantTokens()
            .SelectMany(token => FunctionDeclarationPattern().Matches(token.ValueText))
            .Select(match => match.Groups["name"].Value)
            .ToArray();

        functions.Should().BeEquivalentTo(
            _geodesicTemporaryFunctions,
            "the geometry-service DDL exception permits only these session-local helpers, never persistent functions");
        CountRuntimeDdlStrings(path).Should().Be(functions.Length,
            "the geometry-service exception must not absorb other schema changes");
    }

    [GeneratedRegex(@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+(?<name>[\w.]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FunctionDeclarationPattern();

    private static int CountRuntimeDdlStrings(string path)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
        return tree.GetRoot()
            .DescendantTokens()
            .Sum(token => RuntimeDdlPattern().Count(token.ValueText));
    }

    private static string FindProjectRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Join(current.FullName, "Honua.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Honua.sln from the current test directory.");
    }

    [GeneratedRegex(
        @"(?:^|[;'\r\n])\s*(?:CREATE\s+(?:OR\s+REPLACE\s+)?(?:TEMP(?:ORARY)?\s+)?(?:MATERIALIZED\s+)?(?:TABLE|SCHEMA|INDEX|VIEW|TYPE|DOMAIN|SEQUENCE|FUNCTION|PROCEDURE|TRIGGER|RULE|EXTENSION|POLICY)|ALTER\s+(?:TABLE|SCHEMA|INDEX|VIEW|TYPE|DOMAIN|SEQUENCE|FUNCTION|PROCEDURE|TRIGGER|RULE|EXTENSION|POLICY)|DROP\s+(?:TABLE|SCHEMA|INDEX|VIEW|TYPE|DOMAIN|SEQUENCE|FUNCTION|PROCEDURE|TRIGGER|RULE|EXTENSION|POLICY)|TRUNCATE\s+TABLE)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeDdlPattern();

    private sealed record RuntimeDdlOwner(
        RuntimeDdlCategory Category,
        int ExpectedOccurrenceCount,
        string Owner);

    private enum RuntimeDdlCategory
    {
        GeneratedImportTarget,
        RoutingShadow,
        ExternalSinkTarget,
        ExportArtifact,
        RetentionMaintenance,
        SessionTemporaryFunction,
        SessionTemporaryTable,
        SessionTemporaryView,
        ExtensionBootstrap,
        GeometryFamilyView,
    }
}
