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
        await AdmitPublicationAsync(request, cancellationToken).ConfigureAwait(false);
        await using var databases = await OpenPublicationDatabasesAsync(connectionString, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        if (!databases.SourceIsCatalog)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Imported tables are stored in the server's own database, but this connection reaches another database. "
                + "Use a connection to the server's database.");
        }
    }

    public async Task RequireImportedTableCanBePublishedAsync(
        ImportCommitScope scope, LayerPublishRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        var transaction = (NpgsqlTransaction)scope.Transaction;
        var connection = transaction.Connection!;
        var target = (scope.Schema, scope.PhysicalTable);
        await RequireServableAsGeographyAsync(
            transaction, target, request.GeometryColumn,
            await ReadPublishedSridsAsync(transaction, target, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (await FindExistingLayerAsync(
                connection, transaction, new SourceTableKey(null, scope.Schema, scope.PhysicalTable), cancellationToken)
            .ConfigureAwait(false) is not null)
        {
            return;
        }

        // The import holds its table exclusively, so every read here stays on the import's own connection.
        await using var databases = new PublicationDatabases(connection) { EnclosingTransaction = transaction };
        var validation = await ValidateTableForPublishCoreAsync(
                connection.ConnectionString,
                BuildValidationRequest(request, (scope.Schema, scope.PhysicalTable), NormalizeServiceName(request.ServiceName)),
                cancellationToken,
                databases)
            .ConfigureAwait(false);
        ThrowIfPublishValidationFailed(validation, createEditableCopy: false);

        var publishedSrid = PublishedSrid(validation.ServiceSrid, request, validation.SourceSrid);
        await RequireServableAsGeographyAsync(transaction, target, validation.GeometryColumn, [publishedSrid], cancellationToken)
            .ConfigureAwait(false);
        if (validation.SourceSrid is not (> 0 and var sourceSrid) || sourceSrid == publishedSrid)
        {
            return;
        }

        // A server without the area-of-use function fails the read, which would otherwise abort the import.
        const string savepoint = "area_of_use";
        await transaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var area = await ReadAreaOfUseAsync(connection, publishedSrid, cancellationToken).ConfigureAwait(false);
        await transaction.RollbackAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var extent = await ReadLayerExtentAsync(
                connection, transaction, scope.Schema, scope.PhysicalTable, validation.GeometryColumn, sourceSrid,
                managedLayerId: null, cancellationToken)
            .ConfigureAwait(false);
        await RequireWithinAreaOfUseAsync(
                new AreaOfUseScan(area, transaction, sourceSrid) { Source = (scope.Schema, scope.PhysicalTable, validation.GeometryColumn) },
                extent,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int[]> ReadPublishedSridsAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) source, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE(array_agg(DISTINCT COALESCE(NULLIF(srid, 0), @defaultSrid)), ARRAY[]::int[])
            FROM {LayersTable}
            WHERE table_schema = @schema AND table_name = ANY(@tables) AND source_connection_id IS NULL;
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("defaultSrid", DefaultPublishedSrid);
        command.Parameters.AddWithValue("schema", source.Schema);
        command.Parameters.AddWithValue("tables", PublishedImportLayers.BoundTables(source.Table));
        return (int[])(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // The features table indexes each served geometry as geography, so rows it cannot index fail a publish or a refresh.
    private static async Task RequireServableAsGeographyAsync(
        NpgsqlTransaction transaction,
        (string Schema, string Table) source,
        string? geometryColumn,
        int[] servedSrids,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            return;
        }

        foreach (var srid in servedSrids)
        {
            var served = BuildCanonicalGeometryExpression($"src.{SqlIdentifier.QuoteIdentifier(geometryColumn)}");
            await using var command = new NpgsqlCommand($"""
                SELECT count(ST_Transform({served}, {CatalogExtentSrid})::geography)
                FROM {SqlIdentifier.QuoteIdentifier(source.Schema)}.{SqlIdentifier.QuoteIdentifier(source.Table)} src;
                """, transaction.Connection, transaction)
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

    private sealed record AdmittedPublication(string Schema, string Table, string ServiceName, PublicationScope Scope);

    // The refusals that need only the request and the current catalog, not the source table.
    private async Task<AdmittedPublication> AdmitPublicationAsync(LayerPublishRequest request, CancellationToken cancellationToken)
    {
        var schema = request.Schema?.Trim();
        var table = request.Table?.Trim();
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema and table are required.");
        }

        if (string.IsNullOrWhiteSpace(request.LayerName))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Layer name is required.");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "serviceLayerIndex must be zero or greater.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request, out var sourceMetadataError))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, sourceMetadataError!);
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema or table contains invalid characters.");
        }

        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table));
        }

        var serviceName = NormalizeServiceName(request.ServiceName);
        var publicationScope = ResolvePublicationScope(request.Namespace, _tenantContext?.TenantId);
        var (scopeGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidatePublicationScope(scopeGraph, serviceName, publicationScope);
        PublishedServiceOrganization.RequirePublicNameForNewService(scopeGraph, serviceName, request);
        return new(schema, table, serviceName, publicationScope);
    }
}
