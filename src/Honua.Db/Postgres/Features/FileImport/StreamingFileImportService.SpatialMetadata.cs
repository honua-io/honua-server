// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.Infrastructure;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed class ImportSridValidationException(IReadOnlyList<ImportValidationIssue> issues)
        : Exception(issues[0].Message)
    {
        public IReadOnlyList<ImportValidationIssue> Issues { get; } = issues;
    }

    private sealed record DirectImportGuard(ImportedDatasetSpatialMetadata.Identity Identity, double? CoordinateEpoch);
    private sealed record ImportTargetPreparation
    {
        public required string LoadTableName { get; init; }
        public required bool HadExistingTarget { get; init; }
        public required bool AppendUsesStaging { get; init; }
        public ImportedDatasetSpatialMetadata.Identity? LiveIdentity { get; init; }
        public required int StorageSrid { get; init; }
        public DatumTransformationSelection? RequestedDatumSelection { get; init; }
        public required ImportTargetChange Change { get; init; }
        public ImportKeyField? KeyField { get; init; }
    }

    private sealed record ImportTargetOptions
    {
        public required ImportRequest Request { get; init; }
        public required string Schema { get; init; }
        public required string Table { get; init; }
        public required int SourceSrid { get; init; }
        public double? CoordinateEpoch { get; init; }
    }

    private sealed record ImportTarget(ImportRequest Request, string Schema, string Table);

    // Returns whether the target table already exists.
    private async Task<bool> EnsureTargetAcceptsLoadAsync(
        NpgsqlTransaction transaction, ImportTarget target, CancellationToken cancellationToken)
    {
        var request = target.Request;
        var connection = transaction.Connection!;
        var existed = await ImportTableExistsAsync(connection, target.Schema, target.Table, cancellationToken, transaction);
        if (existed && request.LoadMode.RefusesExistingTarget())
        {
            throw new ImportTargetExistsException();
        }
        await PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(
            transaction,
            new(new(_schemaConfiguration.MetadataSchema, target.Schema, target.Table), request.PublishingServiceName),
            cancellationToken);
        // A replace drops the live table. Prove ownership before resolving geometry:
        // an unowned table may have no geometry column, and that lookup would report
        // a missing identity instead of IMPORT_TARGET_NOT_OWNED. The swap rechecks
        // under its own lock.
        if (existed && request.LoadMode == ImportLoadMode.Replace &&
            !await TargetIsImporterOwnedAsync(connection, target.Schema, target.Table, cancellationToken, transaction))
        {
            throw new ImportTableOwnershipException(target.Schema, target.Table);
        }
        // An append writes the importer's row layout; a table without it was made by someone else.
        if (existed && request.LoadMode is (ImportLoadMode.Append or ImportLoadMode.Upsert) &&
            !await HasImporterLayoutAsync(transaction, (target.Schema, target.Table), cancellationToken))
        {
            throw new ImportTableOwnershipException(target.Schema, target.Table);
        }

        return existed;
    }

    private async Task<ImportTargetPreparation> PrepareImportTargetAsync(
        NpgsqlConnection connection, ImportTargetOptions options, CancellationToken cancellationToken)
    {
        var storageSrid = options.Request.TargetSrid ?? options.SourceSrid;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await ImportedDatasetSpatialMetadata.IsAvailableAsync(
                connection, transaction, _schemaConfiguration.MetadataSchema, cancellationToken))
        {
            throw new NotSupportedException("Imported dataset spatial metadata migration is required before importing.");
        }

        var mode = options.Request.LoadMode;
        var existed = await EnsureTargetAcceptsLoadAsync(
            transaction, new(options.Request, options.Schema, options.Table), cancellationToken);
        ImportedDatasetSpatialMetadata.Identity? identity = null;
        if (existed)
        {
            identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
                connection, transaction, options.Schema, options.Table, "geometry", cancellationToken);
        }
        var keyField = await ImportKeyFields.ResolveAsync(
            new(transaction, new(_schemaConfiguration.MetadataSchema, options.Schema, options.Table)), (options.Request, existed), cancellationToken);
        if (!mode.SwapsInWholeTable())
        {
            if (!existed)
            {
                await EnsureTableAsync(connection, options.Schema, options.Table, storageSrid, cancellationToken, transaction);
                await MarkImportBookkeepingAsync(transaction, (options.Schema, options.Table), cancellationToken);
                identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
                    connection, transaction, options.Schema, options.Table, "geometry", cancellationToken);
                await ImportedDatasetSpatialMetadata.WriteAsync(
                    connection, transaction, _schemaConfiguration.MetadataSchema, options.Schema, options.Table, "geometry",
                    identity.Value, storageSrid, options.CoordinateEpoch, cancellationToken);
            }
            else
            {
                var facts = await ImportedDatasetSpatialMetadata.ReadAsync(
                    connection, transaction, _schemaConfiguration.MetadataSchema, options.Schema, options.Table, "geometry",
                    identity!.Value, cancellationToken);
                storageSrid = await ResolveAppendStorageSridAsync(facts, options, cancellationToken);
            }
            if (mode == ImportLoadMode.Upsert)
            {
                if (!keyField!.IsStored)
                {
                    await ImportKeyFields.DropKeyIndexAsync(transaction, (options.Schema, options.Table), cancellationToken);
                }
                await EnsureUpsertKeyAsync(connection, options.Schema, options.Table, [.. keyField.Names], cancellationToken, transaction);
            }
        }

        var requestedDatumSelection = ResolveRequestedDatumSelection(options.Request, options.SourceSrid, storageSrid);
        var existingRows = existed ? await CountTargetRowsAsync(connection, (options.Schema, options.Table), cancellationToken) : (long?)null;
        var stagedAppend = mode == ImportLoadMode.Append &&
            await TargetIsImporterOwnedAsync(connection, options.Schema, options.Table, cancellationToken, transaction);
        if (options.Request.CommitParticipant is not null && !mode.SwapsInWholeTable() && !stagedAppend)
        {
            // Keep the direct-mode refusal inside preparation so new schema/facts roll back too.
            throw new InvalidDataException(
                "This import must commit its receipt with the rows. The target is not an importer-owned table.");
        }
        var loadTable = mode == ImportLoadMode.CreateValidated
            ? await CreateFreshStagingAsync(transaction, (options.Schema, storageSrid), cancellationToken)
            : mode is ImportLoadMode.Replace or ImportLoadMode.CreateOnly || stagedAppend
            ? await CreateStagingTableAsync(connection, options.Schema, options.Table, storageSrid, cancellationToken, transaction)
            : options.Table;
        if (loadTable != options.Table)
        {
            await MarkImportBookkeepingAsync(transaction, (options.Schema, loadTable), cancellationToken);
        }
        await transaction.CommitSafelyAsync(cancellationToken);
        return new ImportTargetPreparation
        {
            LoadTableName = loadTable,
            HadExistingTarget = existed,
            AppendUsesStaging = stagedAppend,
            LiveIdentity = identity,
            StorageSrid = storageSrid,
            RequestedDatumSelection = requestedDatumSelection,
            Change = TargetBeforeLoad(mode, existingRows),
            KeyField = keyField
        };
    }

    private async Task<int> ResolveAppendStorageSridAsync(
        ImportedDatasetSpatialMetadata.Facts? facts, ImportTargetOptions options, CancellationToken cancellationToken)
    {
        var storageSrid = ResolveAppendStorageSrid(facts, options);
        if (storageSrid == (options.Request.TargetSrid ?? options.SourceSrid))
        {
            // The request pair was validated before preparation; skip extra pooled connections under the lock.
            return storageSrid;
        }
        var issues = await ValidateImportSridsAsync(options.SourceSrid, storageSrid, cancellationToken);
        if (issues.Count > 0)
        {
            throw new ImportSridValidationException(issues);
        }
        return storageSrid;
    }

    private static int ResolveAppendStorageSrid(
        ImportedDatasetSpatialMetadata.Facts? facts, ImportTargetOptions options)
    {
        var storageSrid = options.Request.TargetSrid ?? facts?.StorageSrid ?? options.SourceSrid;
        ImportedDatasetSpatialMetadata.ValidateAppend(facts, storageSrid, options.CoordinateEpoch);
        if (options.CoordinateEpoch.HasValue && options.SourceSrid != storageSrid)
        {
            throw new InvalidDataException(
                "Coordinate epoch cannot be preserved through a CRS transformation; use the source storage CRS.");
        }
        return storageSrid;
    }

    private async Task ValidateDirectImportAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string table,
        int storageSrid, DirectImportGuard guard, CancellationToken cancellationToken)
    {
        var identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
            connection, transaction, schema, table, "geometry", cancellationToken);
        if (identity != guard.Identity)
        {
            throw new InvalidDataException("Import target identity changed while reading the source.");
        }
        var facts = await ImportedDatasetSpatialMetadata.ReadAsync(
            connection, transaction, _schemaConfiguration.MetadataSchema,
            schema, table, "geometry", identity, cancellationToken);
        ImportedDatasetSpatialMetadata.ValidateAppend(facts, storageSrid, guard.CoordinateEpoch);
    }
    // A direct write goes straight into the live table, so each batch is checked against it first: the
    // recorded identity and coordinate system, the declared geometry kind, and on import-owned tables
    // the typed columns, widening a whole-number column whose new values are exact decimals. Returns the import geometry constraint it lifted for the write.
    private async Task<string?> PrepareDirectWriteAsync(
        NpgsqlTransaction transaction, ImportBatchRequest batch, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        var (schema, table) = (batch.SchemaName, batch.TableName);
        await ValidateDirectImportAsync(connection, transaction, schema, table, batch.TargetSrid, batch.DirectGuard!, cancellationToken);
        await ImportPublishedGeometryGuard.ThrowIfDirectWriteDoesNotFitAsync(
            transaction,
            new(new(_schemaConfiguration.MetadataSchema, schema, table), GeometryFamilies(batch.Features), batch.TargetSrid),
            cancellationToken);
        var previousType = await ReadImportedGeometryTypeAsync(connection, transaction, schema, table, cancellationToken);
        if (!await TargetIsImporterOwnedAsync(connection, schema, table, cancellationToken, transaction))
        {
            return previousType;
        }

        batch.FitWarnings.AddRange(await ImportAppendColumnFit.CheckAndWidenDirectRowsAsync(
            transaction,
            new(schema, table, batch.Features.Select(BuildPropertiesJson).ToArray()) { FirstFeature = batch.FirstFeature },
            cancellationToken));
        if (previousType is not null)
        {
            await ClearImportedGeometryTypeAsync(connection, transaction, schema, table, cancellationToken);
        }

        return previousType;
    }

    private static string[] GeometryFamilies(IEnumerable<IFeature> features)
        => features
            .Select(static feature => feature.Geometry switch
            {
                Point or MultiPoint => "POINT",
                LineString or MultiLineString => "LINESTRING",
                Polygon or MultiPolygon => "POLYGON",
                GeometryCollection => "GEOMETRYCOLLECTION",
                _ => null
            })
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static async Task ValidatePromotionIdentityAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, string table,
        ImportedDatasetSpatialMetadata.Identity? expectedIdentity, CancellationToken cancellationToken)
    {
        if (expectedIdentity is null)
        {
            if (await ImportTableExistsAsync(connection, schema, table, cancellationToken, transaction))
            {
                throw new InvalidDataException("Import target identity changed while reading the source.");
            }
            return;
        }
        var current = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
            connection, transaction, schema, table, "geometry", cancellationToken);
        if (current != expectedIdentity.Value)
        {
            throw new InvalidDataException("Import target identity changed while reading the source.");
        }
    }

}
