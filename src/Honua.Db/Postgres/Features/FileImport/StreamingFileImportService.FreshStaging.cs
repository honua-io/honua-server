// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Features;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private static async Task<string> CreateFreshStagingAsync(
        NpgsqlTransaction transaction, (string Schema, int Srid) target, CancellationToken cancellationToken)
    {
        var name = $"stage_{Guid.NewGuid():N}__staging";
        // Strict CREATE refuses collisions; no existing dataset is reused or removed.
        const string formatSql = """
            SELECT format('CREATE SCHEMA IF NOT EXISTS %I; '
                'CREATE TABLE %I.%I (id SERIAL PRIMARY KEY, geometry GEOMETRY CHECK (ST_SRID(geometry) = %s), properties JSONB, created_at TIMESTAMPTZ DEFAULT NOW()); '
                'COMMENT ON TABLE %I.%I IS %L; '
                'CREATE INDEX %I ON %I.%I USING GIST (geometry); '
                'CREATE INDEX %I ON %I.%I USING GIN (properties);',
                @schema, @schema, @name, @srid, @schema, @name, 'honua:import-owned:v1',
                'idx_' || @name || '_geometry', @schema, @name,
                'idx_' || @name || '_properties', @schema, @name)
            """;
        await using var format = new NpgsqlCommand(formatSql, transaction.Connection!, transaction);
        format.Parameters.AddWithValue("schema", target.Schema);
        format.Parameters.AddWithValue("name", name);
        format.Parameters.AddWithValue("srid", target.Srid);
        var sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var create = new NpgsqlCommand(sql, transaction.Connection!, transaction);
        await create.ExecuteNonQueryAsync(cancellationToken);
        return name;
    }

    // Create-only owns a uniquely named staging table and drops only that verified table.
    // Replace and staged append keep the shared sibling cleanup, which also reclaims its sequence and indexes.
    private static Task DropLoadStagingAsync(NpgsqlConnection connection,
        (ImportLoadMode Mode, string Schema, string Table, string Staging) tables, CancellationToken cancellationToken)
        => tables.Mode == ImportLoadMode.CreateValidated
            ? DiscardStagingAsync(connection, (tables.Schema, tables.Staging), cancellationToken)
            : DropStagingTableAsync(connection, tables.Schema, tables.Table, cancellationToken);

    private static async Task DiscardStagingAsync(
        NpgsqlConnection connection, (string Schema, string Staging) tables, CancellationToken cancellationToken)
    {
        // The ownership check locks the table, so the check and the drop share one transaction.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ImportTableOwnership.AssertOwnedAsync(connection, tables.Schema, tables.Staging, cancellationToken))
        {
            return;
        }

        const string formatSql = "SELECT format('DROP TABLE %I.%I', @schema, @staging)";
        await using var format = new NpgsqlCommand(formatSql, connection, transaction);
        format.Parameters.AddWithValue("schema", tables.Schema);
        format.Parameters.AddWithValue("staging", tables.Staging);
        var sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var drop = new NpgsqlCommand(sql, connection, transaction);
        await drop.ExecuteNonQueryAsync(cancellationToken);
        // Callers clean up with CancellationToken.None; never abandon a half-finished discard.
        await transaction.CommitAsync(CancellationToken.None);
    }

    private sealed record CreatedTarget(string Schema, string Table, ImportedDatasetSpatialMetadata.Identity Identity);

    // An append or upsert that created its target and then failed leaves nothing behind: the table and its
    // spatial facts are dropped together, but only while the name still holds the relation this import created.
    private async Task<bool> DiscardCreatedTargetAsync(
        NpgsqlConnection connection, CreatedTarget target, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ImportTableOwnership.AssertOwnedAsync(connection, target.Schema, target.Table, cancellationToken))
        {
            return false;
        }

        var qualifiedTable = $"{SqlIdentifier.QuoteIdentifier(target.Schema)}.{SqlIdentifier.QuoteIdentifier(target.Table)}";
        await using (var relation = new NpgsqlCommand("SELECT to_regclass(@relation)::oid", connection, transaction))
        {
            relation.Parameters.AddWithValue("relation", qualifiedTable);
            if (await relation.ExecuteScalarAsync(cancellationToken) is not uint oid || oid != target.Identity.RelationOid)
            {
                return false;
            }
        }

        await DropOwnedTableInTransactionAsync(transaction, qualifiedTable, cancellationToken);
        await ImportedDatasetSpatialMetadata.DeleteAsync(
            transaction, (_schemaConfiguration.MetadataSchema, target.Schema, target.Table), cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    private static async Task DropOwnedTableInTransactionAsync(
        NpgsqlTransaction transaction, string qualifiedTable, CancellationToken cancellationToken)
    {
        await using var drop = new NpgsqlCommand($"DROP TABLE {qualifiedTable}", transaction.Connection, transaction);
        await drop.ExecuteNonQueryAsync(cancellationToken);
    }

    private void ReportCommittedCompletion(IProgress<ImportProgress>? progress, ImportProgress value)
    {
        try
        {
            progress?.Report(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ImportLog.CompletionNotificationFailed(_logger, exception, value.JobId);
        }
    }

    private static partial class ImportLog
    {
        [LoggerMessage(
            EventId = 7448,
            Level = LogLevel.Warning,
            Message = "Completion notification failed after import {JobId} committed")]
        public static partial void CompletionNotificationFailed(ILogger logger, Exception exception, string jobId);
    }

    private async IAsyncEnumerable<IFeature> ReadGeoJsonFeatures(
        Stream source, ImportLoadMode loadMode, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var reader = loadMode == ImportLoadMode.CreateValidated
            ? new StreamingGeoJsonReader(_limits with { MaxFeaturesPerFile = 0 })
            : _geoJsonReader;
        int? expectedCount = loadMode == ImportLoadMode.CreateValidated
            ? await ValidateCreateOnlyGeoJsonAsync(reader, source, cancellationToken)
            : null;
        var count = 0;
        await foreach (var feature in reader.ReadFeaturesAsync(source, cancellationToken))
        {
            count++;
            yield return feature;
        }
        if (expectedCount.HasValue && count != expectedCount.Value)
        {
            throw new InvalidDataException("Create-only GeoJSON input was not read completely.");
        }
    }

    private static async Task<int> ValidateCreateOnlyGeoJsonAsync(
        StreamingGeoJsonReader reader, Stream source, CancellationToken cancellationToken)
    {
        if (!source.CanSeek)
        {
            throw new InvalidDataException("Create-only GeoJSON input must support complete validation and replay.");
        }
        var validation = await reader.ValidateAsync(source, cancellationToken);
        if (!validation.IsValid)
        {
            throw new InvalidDataException("Create-only GeoJSON input failed complete validation.");
        }
        return validation.FeatureCount;
    }

    // A feature the import cannot store fails only its own row when rows may fail; the reader reports it then.
    private ImportValidationIssue? FileRefusingGeoJsonIssue(GeoJsonValidationResult validation)
        => validation.Issues.FirstOrDefault(issue => issue.Severity == ImportValidationSeverity.Error
            && (issue.FeatureIndex is null || !_limits.ContinueOnError));

    private const string CreateOnlyFormatMessage = "Create-only imports accept GeoJSON or CSV with complete input validation.";

    private static bool SupportsCreateOnly(SupportedFileFormat? format)
        => format is SupportedFileFormat.GeoJson or SupportedFileFormat.Csv;

    // Other load modes keep a CSV row whose geometry could not be parsed or geocoded, without a
    // geometry, and ignore fields beyond the header. A create-only dataset must be complete, so a
    // missing geometry source or any such row refuses the import. A blank address counts as not
    // geocoded, and a row with no values is a blank line.
    private static void ThrowIfCreateOnlyCsvIncomplete(CsvGeometryDiagnostics diagnostics)
    {
        if (!diagnostics.GeometrySourceMapped)
        {
            throw new InvalidDataException(
                "Create-only CSV import refused: no geometry column was found. Name longitude and latitude columns "
                + "(longitudeColumn/latitudeColumn), a WKT column (wkt/geom/geometry/shape), or an addressColumn where "
                + "geocoding is available; no dataset was created.");
        }
        var problems = DescribeIncompleteCsvRows(diagnostics);
        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                $"Create-only CSV import refused: {string.Join("; ", problems)}. Fix those rows and retry; no dataset was created.");
        }
    }

    private static List<string> DescribeIncompleteCsvRows(CsvGeometryDiagnostics diagnostics)
    {
        const int listedRows = 10;
        var problems = new List<string>(3);
        if (diagnostics.UnparseableGeometryRows > 0)
        {
            problems.Add($"{CountRows(diagnostics.UnparseableGeometryRows)} an unparseable geometry");
        }
        if (diagnostics.ExtraFieldRows > 0)
        {
            problems.Add($"{CountRows(diagnostics.ExtraFieldRows)} more fields than the header row");
        }
        if (diagnostics.GeocodeFailureCount > 0)
        {
            var rows = string.Join(", ", diagnostics.GeocodeFailures.Take(listedRows).Select(static failure => failure.RowNumber));
            var more = diagnostics.GeocodeFailureCount > listedRows ? ", ..." : string.Empty;
            problems.Add($"{CountRows(diagnostics.GeocodeFailureCount)} an address that could not be geocoded (data rows {rows}{more})");
        }
        return problems;
    }

    private static string CountRows(int count) => count == 1 ? "1 row has" : $"{count} rows have";

    private async IAsyncEnumerable<IFeature> EnforceCreateOnlyFeatureLimit(
        IAsyncEnumerable<IFeature> features, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var count = 0L;
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            if (_limits.MaxFeaturesPerFile > 0 && ++count > _limits.MaxFeaturesPerFile)
            {
                throw new InvalidDataException("Create-only input exceeds the maximum feature count.");
            }
            yield return feature;
        }
    }

    private static async Task PromoteFreshStagingTableAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        await ImportTableOwnership.AssertExistingOwnedAsync(
            transaction.Connection!, promotion.Schema, promotion.StagingTable, cancellationToken);
        // Rename without DROP: a target created after the absence check must cause a
        // collision, even when its creator does not take the import advisory lock.
        // PostgreSQL format(%I) quotes every identifier, including canonical index names.
        // The key and sequence keep the staging table's unique stem: target-derived names can belong to a sibling.
        const string renameSql = """
            SELECT format(
                'ALTER TABLE %I.%I RENAME TO %I; '
                'ALTER INDEX IF EXISTS %I.%I RENAME TO %I; '
                'ALTER INDEX IF EXISTS %I.%I RENAME TO %I; '
                'ALTER INDEX IF EXISTS %I.%I RENAME TO %I; '
                'ALTER SEQUENCE IF EXISTS %I.%I RENAME TO %I;',
                @schema, @staging, @target,
                @schema, 'idx_' || @staging || '_geometry', honua.import_index_name(@target, 'geometry'),
                @schema, 'idx_' || @staging || '_properties', honua.import_index_name(@target, 'properties'),
                @schema, @staging || '_pkey', left(@staging, -length('__staging')) || '_pkey',
                @schema, @staging || '_id_seq', left(@staging, -length('__staging')) || '_id_seq')
            """;
        await using var format = new NpgsqlCommand(renameSql, transaction.Connection!, transaction);
        format.Parameters.AddWithValue("schema", promotion.Schema);
        format.Parameters.AddWithValue("staging", promotion.StagingTable);
        format.Parameters.AddWithValue("target", promotion.Table);
        var sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var rename = new NpgsqlCommand(sql, transaction.Connection!, transaction);
        await rename.ExecuteNonQueryAsync(cancellationToken);
    }
}
