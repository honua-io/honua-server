// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private const int DefaultPublishedSrid = 4326;

    public async Task RequireImportCanBePublishedAsync(
        string connectionString, LayerPublishRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        RequireValidRequest(request);
        await using var databases = await OpenPublicationDatabasesAsync(connectionString, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        if (!databases.SourceIsCatalog)
        {
            throw InvalidPublication(
                "Imported tables are stored in the server's own database, but this connection reaches another database. "
                + "Use a connection to the server's database.");
        }

        // Refreshing a layer creates no publication, so the import need not repeat the service's namespace.
        if (!request.RefreshesPublishedLayer
            || !await IsPublishedInRequestedServiceAsync((connectionString, databases.Catalog), request, cancellationToken).ConfigureAwait(false))
        {
            await AdmitPublicationAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    // Listing the service requires a tenant that can see it.
    private async Task<bool> IsPublishedInRequestedServiceAsync(
        (string ConnectionString, NpgsqlConnection Connection) catalog, LayerPublishRequest request, CancellationToken cancellationToken)
    {
        var (schema, table) = RequireSourceTable(request);
        var layerId = await FindExistingLayerAsync(catalog.Connection, null, new SourceTableKey(null, schema, table), cancellationToken)
            .ConfigureAwait(false);
        return layerId is not null
            && (await ListPublishedLayersAsync(catalog.ConnectionString, NormalizeServiceName(request.ServiceName), cancellationToken)
                .ConfigureAwait(false)).Any(layer => layer.StorageLayerId == layerId);
    }

    public async Task RequireImportedTableCanBePublishedAsync(
        ImportCommitScope scope, LayerPublishRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        var rows = new ImportedRows((NpgsqlTransaction)scope.Transaction, scope.Schema, scope.PhysicalTable)
        {
            GeometryColumn = request.GeometryColumn
        };
        await RequireServableByLayersOfAsync(
            rows, new(_schemaConfiguration.MetadataSchema, rows.Schema, rows.Table), cancellationToken).ConfigureAwait(false);
        if (await FindExistingLayerAsync(
                rows.Connection, rows.Transaction, new SourceTableKey(null, rows.Schema, rows.Table), cancellationToken)
            .ConfigureAwait(false) is null)
        {
            await RequireNewLayerCanBePublishedAsync(rows, request, cancellationToken).ConfigureAwait(false);
        }
        else if (!request.RefreshesPublishedLayer)
        {
            // Publishing the table again validates it again, and only then finds the layer to reuse.
            var validation = await ValidateImportedRowsAsync(rows, request, cancellationToken).ConfigureAwait(false);
            ThrowIfPublishValidationFailed(validation, allowPublishedTable: true);
        }
    }

    // The rows can still be in a staging table that is about to replace the table the layers read.
    internal static async Task RequireServableByLayersOfAsync(
        ImportedRows rows, PublishedImportLayers.Table publishedTable, CancellationToken cancellationToken)
    {
        var srids = await ReadPublishedSridsAsync(rows.Transaction, publishedTable, cancellationToken).ConfigureAwait(false);
        await RequireServableAsGeographyAsync(rows, srids, cancellationToken).ConfigureAwait(false);
    }

    // The import holds its table exclusively, so every read of its rows stays on the import's own connection.
    internal sealed record ImportedRows(NpgsqlTransaction Transaction, string Schema, string Table)
    {
        public string? GeometryColumn { get; init; }

        public NpgsqlConnection Connection => Transaction.Connection!;
    }

    private async Task<TablePublishValidationResult> ValidateImportedRowsAsync(
        ImportedRows rows, LayerPublishRequest request, CancellationToken cancellationToken)
    {
        await using var databases = new PublicationDatabases(rows.Connection) { EnclosingTransaction = rows.Transaction };
        return await ValidateTableForPublishCoreAsync(
                rows.Connection.ConnectionString,
                BuildValidationRequest(request, (rows.Schema, rows.Table), NormalizeServiceName(request.ServiceName)),
                cancellationToken,
                databases)
            .ConfigureAwait(false);
    }

    private async Task RequireNewLayerCanBePublishedAsync(
        ImportedRows rows, LayerPublishRequest request, CancellationToken cancellationToken)
    {
        var validation = await ValidateImportedRowsAsync(rows, request, cancellationToken).ConfigureAwait(false);
        ThrowIfPublishValidationFailed(validation, allowPublishedTable: false);

        var publishedSrid = PublishedSrid(validation.ServiceSrid, request, validation.SourceSrid);
        var validatedRows = rows with { GeometryColumn = validation.GeometryColumn };
        await RequireServableAsGeographyAsync(validatedRows, [publishedSrid], cancellationToken).ConfigureAwait(false);
        if (validation.SourceSrid is > 0 and var sourceSrid && sourceSrid != publishedSrid)
        {
            await RequireWithinAreaOfUseAsync(validatedRows, (sourceSrid, publishedSrid), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task RequireWithinAreaOfUseAsync(
        ImportedRows rows, (int Source, int Published) srids, CancellationToken cancellationToken)
    {
        // A server without the area-of-use function fails the read, which would otherwise abort the import.
        const string savepoint = "area_of_use";
        await rows.Transaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var area = await ReadAreaOfUseAsync(rows.Connection, srids.Published, cancellationToken).ConfigureAwait(false);
        await rows.Transaction.RollbackAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var extent = await ReadLayerExtentAsync(
                rows.Connection, rows.Transaction, rows.Schema, rows.Table, rows.GeometryColumn, srids.Source,
                managedLayerId: null, cancellationToken)
            .ConfigureAwait(false);
        await RequireWithinAreaOfUseAsync(
                new AreaOfUseScan(area, rows.Transaction, srids.Source) { Source = (rows.Schema, rows.Table, rows.GeometryColumn) },
                extent,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<int[]> ReadPublishedSridsAsync(
        NpgsqlTransaction transaction, PublishedImportLayers.Table publishedTable, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE(
                array_agg(DISTINCT COALESCE(NULLIF(srid, 0), NULLIF(storage_srid, 0), @defaultSrid)), ARRAY[]::int[])
            FROM {SchemaSearchPath.QualifyTable("layers", publishedTable.MetadataSchema)}
            WHERE table_schema = @schema AND table_name = ANY(@tables) AND source_connection_id IS NULL;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("defaultSrid", DefaultPublishedSrid);
        command.Parameters.AddWithValue("schema", publishedTable.Schema);
        command.Parameters.AddWithValue("tables", PublishedImportLayers.BoundTables(publishedTable.Name));
        return (int[])(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // The features table indexes each served geometry as geography, so rows it cannot index fail a publish or a refresh.
    private static async Task RequireServableAsGeographyAsync(
        ImportedRows rows, int[] servedSrids, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rows.GeometryColumn))
        {
            return;
        }

        var served = BuildCanonicalGeometryExpression($"src.{SqlIdentifier.QuoteIdentifier(rows.GeometryColumn)}");
        foreach (var srid in servedSrids)
        {
            await using var command = new NpgsqlCommand($"""
                SELECT count(ST_Transform({served}, {CatalogExtentSrid})::geography)
                FROM {SqlIdentifier.QuoteIdentifier(rows.Schema)}.{SqlIdentifier.QuoteIdentifier(rows.Table)} src;
                """, rows.Connection, rows.Transaction)
            {
                CommandTimeout = 0
            };
            command.Parameters.AddWithValue("srid", srid);
            try
            {
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (AntipodalEdgeRefusal.Matches(ex))
            {
                throw AntipodalEdgeRefusal.Create();
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InternalError)
            {
                throw InvalidPublication(
                    $"Some rows have coordinates that cannot be converted to EPSG:{srid}, the coordinate system the layer is served in.");
            }
        }
    }

    private static int PublishedSrid(int? serviceSrid, LayerPublishRequest request, int? sourceSrid)
        => (serviceSrid ?? request.Srid ?? sourceSrid) is > 0 and var srid ? srid : DefaultPublishedSrid;

    private static TablePublishValidationRequest BuildValidationRequest(
        LayerPublishRequest request, (string Schema, string Table) source, string serviceName)
        => new()
        {
            AllowEmptyTable = request.AllowEmptyTable,
            ManagedStore = request.StorageMode == LayerStorageMode.Managed || request.CreateEditableCopy,
            ExactTypes = request.ExactTypes,
            TemporalColumn = request.TemporalColumn,
            Schema = source.Schema,
            Table = source.Table,
            LayerName = request.LayerName,
            ServiceName = serviceName,
            TargetSrid = request.Srid,
            GeometryColumn = request.GeometryColumn,
            GeometryType = request.GeometryType,
            PrimaryKey = request.PrimaryKey,
            Fields = request.Fields,
            ConnectionEndpointFingerprint = request.ConnectionEndpointFingerprint,
            CommittedSinkPublication = request.CommittedSinkPublication
        };

    private sealed record AdmittedPublication((string Schema, string Table) Source, string ServiceName, PublicationScope Scope);

    // The refusals that need only the request and the current catalog, not the source table.
    private async Task<AdmittedPublication> AdmitPublicationAsync(LayerPublishRequest request, CancellationToken cancellationToken)
    {
        var source = RequireValidRequest(request);
        var serviceName = NormalizeServiceName(request.ServiceName);
        var publicationScope = ResolvePublicationScope(request.Namespace, _tenantContext?.TenantId);
        var (scopeGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidatePublicationScope(scopeGraph, serviceName, publicationScope);
        PublishedServiceOrganization.RequireNewService(scopeGraph, serviceName, request);
        PublishedServiceOrganization.RequirePublicNameForNewService(scopeGraph, serviceName, request);
        return new(source, serviceName, publicationScope);
    }

    private (string Schema, string Table) RequireValidRequest(LayerPublishRequest request)
    {
        var source = RequireSourceTable(request);
        if (string.IsNullOrWhiteSpace(request.LayerName))
        {
            throw InvalidPublication("Layer name is required.");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw InvalidPublication("serviceLayerIndex must be zero or greater.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request, out var sourceMetadataError))
        {
            throw InvalidPublication(sourceMetadataError!);
        }

        return source;
    }

    private (string Schema, string Table) RequireSourceTable(LayerPublishRequest request)
    {
        var schema = request.Schema?.Trim();
        var table = request.Table?.Trim();
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table))
        {
            throw InvalidPublication("Schema and table are required.");
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            throw InvalidPublication("Schema or table contains invalid characters.");
        }

        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            throw InvalidPublication(CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table));
        }

        return (schema, table);
    }

    private static LayerPublishingException InvalidPublication(string message)
        => new(LayerPublishingErrorKind.Validation, message);
}
