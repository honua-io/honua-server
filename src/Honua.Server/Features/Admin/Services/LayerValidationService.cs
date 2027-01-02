// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PermanentFilterLanguages = Honua.Core.Features.Metadata.Domain.V2.MetadataV2PermanentFilterLanguages;

namespace Honua.Server.Features.Admin.Services;

internal sealed record LayerValidationDependencies(
    ITableDiscoveryService TableDiscoveryService,
    IAdoNetDatabaseConnectionProvider ConnectionProvider,
    ISecureConnectionResolver? ConnectionResolver = null)
{
    internal Func<DbConnection, SqlQueryIntrospectionRequest, CancellationToken, Task<SqlQueryIntrospectionResult>>? SqlQueryIntrospector { get; init; }
    public ILogger<LayerValidationService>? Logger { get; init; }
}

internal sealed partial class LayerValidationService(
    LayerValidationDependencies storage,
    IFilterExpressionService filterExpressionService,
    IMetadataV2GraphProvider metadataV2GraphProvider)
{
    internal const string ConnectionCheckCode = "storage-connection";
    internal const string TableDiscoveryCheckCode = "storage-table-discovery";

    private readonly ITableDiscoveryService tableDiscoveryService = storage.TableDiscoveryService;
    private readonly IAdoNetDatabaseConnectionProvider connectionProvider = storage.ConnectionProvider;
    private readonly ISecureConnectionResolver? connectionResolver = storage.ConnectionResolver;
    private readonly Func<DbConnection, SqlQueryIntrospectionRequest, CancellationToken, Task<SqlQueryIntrospectionResult>>? sqlQueryIntrospector = storage.SqlQueryIntrospector;
    private readonly ILogger<LayerValidationService> _logger = storage.Logger ?? NullLogger<LayerValidationService>.Instance;
    private const string SeverityPass = "pass";
    private const string SeverityWarning = "warning";
    private const string SeverityError = "error";

    public async Task<ResourceValidationResult<LayerValidationResponse>> ValidateLayerAsync(
        int storageLayerId,
        CancellationToken cancellationToken = default)
    {
        if (storageLayerId < 0)
        {
            return ResourceValidationResult.NotFound<LayerValidationResponse>($"Layer {storageLayerId} not found.");
        }

        var snapshot = await metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolution = snapshot.ResolveStorageResource(storageLayerId);
        if (resolution.IsAmbiguous)
        {
            return ResourceValidationResult.AmbiguousIdentifier<LayerValidationResponse>(resolution.ConflictDetail!);
        }
        var resource = resolution.Resource;
        if (resource is null)
        {
            return ResourceValidationResult.NotFound<LayerValidationResponse>($"Layer {storageLayerId} not found.");
        }

        var checks = new List<LayerValidationCheck>
        {
            Pass("catalog-layer", $"Layer {storageLayerId} exists in the metadata v2 graph.")
        };
        ValidatePermanentFilter(resource, checks);
        ValidatePublishedLayerPermanentFilters(snapshot, resource, checks);

        if (!snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(storageLayerId, out var storageBinding))
        {
            checks.Add(Error(
                "storage-mapping",
                "Layer does not define a metadata v2 storage binding."));

            return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, null, checks));
        }

        var source = new LayerStorageSource(storageLayerId, resource, storageBinding);
        var storageMapping = storageBinding.StorageType == MetadataV2StorageType.SqlQuery
            ? ResolveSqlQueryStorageMapping(source, checks)
            : ResolveStorageMapping(source, checks);
        if (storageMapping == null)
        {
            return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, null, checks));
        }

        checks.Add(Pass(
            "storage-mapping",
            $"Layer is mapped to '{storageMapping.QualifiedName}'."));

        var (table, discoveryError) = await DiscoverStorageTableAsync(storageMapping, cancellationToken)
            .ConfigureAwait(false);
        if (discoveryError is not null)
        {
            checks.Add(discoveryError);
            return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, storageMapping, checks));
        }

        if (table == null)
        {
            checks.Add(Error(
                "storage-table",
                "Mapped storage table was not found, is excluded from discovery, or cannot be read by the server's database role.",
                storageMapping.QualifiedName,
                null));

            return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, storageMapping, checks));
        }

        // Discovery finds only relations with a readable column, so an empty list means that reading them failed.
        if (table.Columns.Count == 0)
        {
            checks.Add(Error(TableDiscoveryCheckCode, "Columns of the mapped storage table could not be read.", storageMapping.QualifiedName));
            return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, storageMapping, checks));
        }

        checks.Add(storageMapping.IsSqlQuery
            ? Pass(SqlQueryCheckCode, "Mapped SQL query is valid against its backing storage.")
            : Pass("storage-table", $"Mapped storage table '{table.Schema}.{table.Table}' is discoverable."));

        ValidatePrimaryKey(storageMapping, table, checks);
        ValidateGeometry(resource, storageMapping, table, checks);
        ValidateSrid(storageMapping, table, checks);
        ValidateDeclaredFields(new FieldValidationInput(resource, storageMapping, table), checks);

        return ResourceValidationResult.Success(BuildResponse(storageLayerId, resource, storageMapping, checks));
    }

    private async Task<(TableInfo? Table, LayerValidationCheck? Error)> DiscoverStorageTableAsync(
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(storageMapping.ConnectionId))
        {
            return await DiscoverExternalTableAsync(storageMapping, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = await connectionProvider
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storageMapping.IsSqlQuery)
        {
            return await IntrospectSqlQueryAsync(connection, storageMapping, cancellationToken).ConfigureAwait(false);
        }

        var table = await FindStorageTableAsync(connection, storageMapping, cancellationToken)
            .ConfigureAwait(false);
        return (table, null);
    }

    private async Task<(TableInfo? Table, LayerValidationCheck? Error)> DiscoverExternalTableAsync(
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        LayerValidationCheck ConnectionError(string message) => Error(ConnectionCheckCode, message, storageMapping.ConnectionId, null);

        var (connectionString, resolveError) = await ResolveExternalConnectionStringAsync(
                storageMapping, cancellationToken)
            .ConfigureAwait(false);
        if (resolveError is not null)
        {
            return (null, ConnectionError(resolveError));
        }

        NpgsqlConnection externalConnection;
        try
        {
            externalConnection = new NpgsqlConnection(connectionString);
        }
        catch (ArgumentException ex)
        {
            LogExternalConnectionUnsupported(storageMapping.StorageLayerId, storageMapping.ConnectionId!, ex.GetType().Name);
            return (null, ConnectionError("Mapped external storage connection is not a supported PostgreSQL connection."));
        }

        await using (externalConnection)
        {
            try
            {
                await externalConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsExternalDatabaseFailure(ex))
            {
                LogExternalConnectionOpenFailed(storageMapping.StorageLayerId, storageMapping.ConnectionId!, ex);
                return (null, ConnectionError("Mapped external storage connection could not be opened."));
            }

            return await ReadExternalTableAsync(externalConnection, storageMapping, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(TableInfo? Table, LayerValidationCheck? Error)> ReadExternalTableAsync(
        NpgsqlConnection openConnection,
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        if (storageMapping.IsSqlQuery)
        {
            return await IntrospectSqlQueryAsync(openConnection, storageMapping, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return (await FindStorageTableAsync(openConnection, storageMapping, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (IsExternalDatabaseFailure(ex))
        {
            LogExternalTableReadFailed(storageMapping.StorageLayerId, storageMapping.ConnectionId!, ex);
            return (null, Error(TableDiscoveryCheckCode,
                "Tables on the mapped external storage connection could not be read.", storageMapping.ConnectionId, null));
        }
    }

    private static bool IsExternalDatabaseFailure(Exception exception)
        => exception is DbException or TimeoutException or System.Security.Authentication.AuthenticationException
            or ServiceUnavailableException or DataConnectionUnusableException;

    private async Task<(string? ConnectionString, string? Error)> ResolveExternalConnectionStringAsync(
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        if (connectionResolver is null)
        {
            return (null, "Secure connection resolver is unavailable for external storage binding.");
        }

        var rawConnectionId = storageMapping.ConnectionId!;
        try
        {
            var connectionString = Guid.TryParse(rawConnectionId, out var connectionId)
                ? await connectionResolver.ResolveConnectionStringAsync(connectionId, cancellationToken).ConfigureAwait(false)
                : await connectionResolver.ResolveConnectionStringAsync(rawConnectionId, cancellationToken).ConfigureAwait(false);
            return (connectionString, null);
        }
        catch (Exception ex) when (ex is ArgumentException or ResourceNotFoundException or UnauthorizedAccessException or InvalidOperationException or ServiceUnavailableException or DataConnectionInactiveException)
        {
            LogExternalConnectionResolutionFailed(storageMapping.StorageLayerId, rawConnectionId, ex);
            return (null, "Mapped external storage connection could not be resolved.");
        }
    }

    private async Task<TableInfo?> FindStorageTableAsync(
        DbConnection connection,
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        if (storageMapping.IsManagedStore)
        {
            return await tableDiscoveryService
                .DiscoverManagedFeatureTableAsync(
                    connection,
                    new ManagedFeatureTableLookup { Schema = storageMapping.SchemaName, GeometryColumn = storageMapping.GeometryColumn },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var matched = await TryDiscoverConfiguredTableAsync(connection, storageMapping, cancellationToken)
            .ConfigureAwait(false);
        if (matched is not null)
        {
            return matched;
        }

        var tables = await tableDiscoveryService
            .DiscoverPostGisTablesAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        var table = FindTable(tables, storageMapping);
        return table is null && !string.IsNullOrWhiteSpace(storageMapping.SchemaName)
            ? await tableDiscoveryService.DiscoverNonSpatialTableAsync(
                connection, storageMapping.SchemaName, storageMapping.TableName, cancellationToken).ConfigureAwait(false)
            : table;
    }

    private Task<TableInfo?> TryDiscoverConfiguredTableAsync(
        DbConnection connection,
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(storageMapping.SchemaName)
            ? Task.FromResult<TableInfo?>(null)
            : tableDiscoveryService.DiscoverTableAsync(
                connection,
                new TableDiscoveryLookup
                {
                    Schema = storageMapping.SchemaName,
                    Table = storageMapping.TableName,
                    GeometryColumn = storageMapping.GeometryColumn
                },
                cancellationToken);

    private static TableInfo? FindTable(
        IReadOnlyCollection<TableInfo> tables,
        StorageValidationMapping storageMapping)
    {
        if (!string.IsNullOrWhiteSpace(storageMapping.SchemaName))
        {
            return tables.FirstOrDefault(table =>
                table.Schema.Equals(storageMapping.SchemaName, StringComparison.OrdinalIgnoreCase) &&
                table.Table.Equals(storageMapping.TableName, StringComparison.OrdinalIgnoreCase));
        }

        return tables.FirstOrDefault(table =>
            table.Table.Equals(storageMapping.TableName, StringComparison.OrdinalIgnoreCase));
    }

    private static void ValidatePrimaryKey(
        StorageValidationMapping storageMapping,
        TableInfo table,
        List<LayerValidationCheck> checks)
    {
        var primaryKeyColumn = FindColumn(table, storageMapping.PrimaryKeyColumn);
        if (primaryKeyColumn == null)
        {
            checks.Add(Error(
                "primary-key-column",
                "Mapped primary key column is missing from the storage table.",
                storageMapping.PrimaryKeyColumn,
                null));
            return;
        }

        checks.Add(Pass(
            "primary-key-column",
            $"Primary key column '{primaryKeyColumn.Name}' exists."));
    }

    private static void ValidateGeometry(
        MetadataV2Object resource,
        StorageValidationMapping storageMapping,
        TableInfo table,
        List<LayerValidationCheck> checks)
    {
        var hasGeometry = resource.ReadGeometryType() != MetadataV2GeometryType.None ||
            resource.FindPrimaryGeometryField() is not null;
        if (!hasGeometry)
        {
            checks.Add(Pass("geometry-column", "Layer is non-spatial."));
            return;
        }

        var expectedGeometryColumn = storageMapping.GeometryColumn;
        if (string.IsNullOrWhiteSpace(expectedGeometryColumn))
        {
            checks.Add(Error(
                "geometry-column",
                "Layer is spatial but does not define a mapped geometry column."));
            return;
        }

        if (string.IsNullOrWhiteSpace(table.GeometryColumn))
        {
            checks.Add(Error(
                "geometry-column",
                "Storage table no longer exposes a geometry column.",
                expectedGeometryColumn,
                null));
            return;
        }

        if (!table.GeometryColumn.Equals(expectedGeometryColumn, StringComparison.Ordinal))
        {
            checks.Add(Error(
                "geometry-column",
                "Storage table geometry column does not match layer metadata.",
                expectedGeometryColumn,
                table.GeometryColumn));
            return;
        }

        checks.Add(Pass(
            "geometry-column",
            $"Geometry column '{table.GeometryColumn}' exists."));
    }

    private static void ValidateSrid(
        StorageValidationMapping storageMapping,
        TableInfo table,
        List<LayerValidationCheck> checks)
    {
        var expectedSrid = storageMapping.StorageSrid;
        var actualSrid = table.Srid;

        if (expectedSrid is null or <= 0)
        {
            checks.Add(Warning(
                "storage-srid",
                "Layer metadata does not define an expected storage SRID.",
                null,
                actualSrid?.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        if (actualSrid is null or <= 0)
        {
            checks.Add(BuildMissingSridCheck(storageMapping, expectedSrid.Value, actualSrid));
            return;
        }

        if (actualSrid.Value != expectedSrid.Value)
        {
            checks.Add(Error(
                "storage-srid",
                "Storage table SRID does not match layer storage metadata.",
                expectedSrid.Value.ToString(CultureInfo.InvariantCulture),
                actualSrid.Value.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        checks.Add(Pass(
            "storage-srid",
            $"Storage SRID {actualSrid.Value} matches layer metadata."));
    }

    private static LayerValidationCheck BuildMissingSridCheck(
        StorageValidationMapping storageMapping,
        int expectedSrid,
        int? actualSrid)
    {
        var expected = expectedSrid.ToString(CultureInfo.InvariantCulture);
        var actual = actualSrid?.ToString(CultureInfo.InvariantCulture);
        return storageMapping.IsManagedStore
            ? Pass(
                "storage-srid",
                $"Managed feature store geometry column is untyped; layer rows use SRID {expected}.",
                expected,
                actual)
            : Error(
                "storage-srid",
                "Storage table does not report a valid SRID.",
                expected,
                actual);
    }

    private sealed record FieldValidationInput(
        MetadataV2Object Resource,
        StorageValidationMapping Mapping,
        TableInfo Table);

    private static void ValidateDeclaredFields(
        FieldValidationInput input,
        List<LayerValidationCheck> checks)
    {
        var storesAttributesAsDocument = !string.IsNullOrWhiteSpace(input.Mapping.AttributesColumn);
        var hasAttributesColumn = ValidateAttributesColumn(input.Mapping, input.Table, checks);
        ValidateLayerDiscriminatorColumn(input.Mapping, input.Table, checks);

        if (storesAttributesAsDocument && !hasAttributesColumn)
        {
            return;
        }

        foreach (var field in input.Resource.SchemaFields)
        {
            if (!IsPhysicalOrDocumentAttributeField(field))
            {
                continue;
            }

            var sourceColumn = string.IsNullOrWhiteSpace(field.SourceColumn) ? field.Name : field.SourceColumn;
            if (storesAttributesAsDocument)
            {
                checks.Add(Pass(
                    "declared-field",
                    $"Declared field '{field.Name}' is stored in '{input.Mapping.AttributesColumn}'.",
                    sourceColumn,
                    input.Mapping.AttributesColumn));
                continue;
            }

            checks.Add(ValidatePhysicalField(field, sourceColumn, input.Table));
        }
    }

    private static bool IsPhysicalOrDocumentAttributeField(MetadataV2Field field)
        => !string.IsNullOrWhiteSpace(field.Name)
            && string.IsNullOrWhiteSpace(field.Expression)
            && field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography);

    private static LayerValidationCheck ValidatePhysicalField(
        MetadataV2Field field,
        string sourceColumn,
        TableInfo table)
    {
        var column = FindColumn(table, sourceColumn);
        if (column is null)
        {
            return Error("declared-field", $"Declared field '{field.Name}' is missing from the storage table.", sourceColumn, null);
        }

        return HasIncompatibleColumnType(field.Type, column.DataType)
            ? Error(
                "declared-field",
                $"Declared field '{field.Name}' changed to an incompatible column type.",
                sourceColumn,
                column.DataType)
            : Pass("declared-field", $"Declared field '{field.Name}' exists.", sourceColumn, sourceColumn);
    }

    private static bool ValidateAttributesColumn(
        StorageValidationMapping storageMapping,
        TableInfo table,
        List<LayerValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(storageMapping.AttributesColumn))
        {
            return false;
        }

        var column = FindColumn(table, storageMapping.AttributesColumn);
        if (column is null)
        {
            checks.Add(Error("attributes-column", "Mapped attributes column is missing from the storage table.", storageMapping.AttributesColumn, null));
            return false;
        }

        if (HasIncompatibleColumnType(MetadataV2FieldType.Json, column.DataType))
        {
            checks.Add(Error("attributes-column", "Mapped attributes column changed to an incompatible column type.", storageMapping.AttributesColumn, column.DataType));
            return false;
        }

        checks.Add(Pass("attributes-column", $"Attributes column '{storageMapping.AttributesColumn}' exists."));
        return true;
    }

    private static bool HasIncompatibleColumnType(MetadataV2FieldType publishedType, string sourceDataType)
        => !string.IsNullOrWhiteSpace(sourceDataType) && PublishFieldTypePolicy.ChangesTypeFamily(publishedType, sourceDataType);

    private static void ValidateLayerDiscriminatorColumn(
        StorageValidationMapping storageMapping,
        TableInfo table,
        List<LayerValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(storageMapping.LayerDiscriminatorColumn))
        {
            return;
        }

        checks.Add(FindColumn(table, storageMapping.LayerDiscriminatorColumn) is not null
            ? Pass("layer-discriminator-column", $"Layer discriminator column '{storageMapping.LayerDiscriminatorColumn}' exists.")
            : Error("layer-discriminator-column", "Mapped layer discriminator column is missing from the storage table.", storageMapping.LayerDiscriminatorColumn, null));
    }

    private void ValidatePermanentFilter(
        MetadataV2Object resource,
        List<LayerValidationCheck> checks)
    {
        var permanentFilter = resource.PermanentFilter;
        if (permanentFilter == null || string.IsNullOrWhiteSpace(permanentFilter.Expression))
        {
            checks.Add(Pass(
                "permanent-filter",
                "No permanent layer filter is configured."));
            return;
        }

        if (PermanentFilterLanguages.Resolve(permanentFilter.Language) is not { } filterLanguage)
        {
            checks.Add(Error(
                "permanent-filter",
                "Saved permanent filter uses an unsupported language.",
                "arcgis-sql, cql2-text, cql2-json",
                permanentFilter.Language));
            return;
        }

        var parse = filterExpressionService.ParseAndNormalize(filterLanguage, permanentFilter.Expression, resource);
        if (!parse.IsSuccess || parse.Expression is null)
        {
            checks.Add(Error(
                "permanent-filter",
                "Saved permanent filter is invalid.",
                permanentFilter.Expression,
                parse.ErrorMessage ?? "Invalid filter."));
            return;
        }

        var translation = filterExpressionService.Translate(parse.Expression, resource);
        if (!translation.IsSuccess)
        {
            checks.Add(Error(
                "permanent-filter",
                "Saved permanent filter is invalid.",
                permanentFilter.Expression,
                translation.ErrorMessage ?? "Invalid filter."));
            return;
        }

        checks.Add(Pass(
            "permanent-filter",
            "Saved permanent layer filter is valid.",
            permanentFilter.Expression,
            permanentFilter.Language));
    }

    private static StorageValidationMapping? ResolveStorageMapping(
        LayerStorageSource source,
        List<LayerValidationCheck> checks)
    {
        var (storageLayerId, resource, storageBinding) = source;
        if (storageBinding.StorageType is not (MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView))
        {
            checks.Add(Error(
                "storage-mapping",
                "Storage binding is not a relational table, SQL view, or SQL query.",
                $"{MetadataV2StorageType.RelationalTable}, {MetadataV2StorageType.SqlView}, or {MetadataV2StorageType.SqlQuery}",
                storageBinding.StorageType.ToString()));
            return null;
        }

        var (_, tableName) = storageBinding.ResolveRelationalTable();

        var primaryKeyColumn = storageBinding.ReadStringOption("primaryKeyColumn")
            ?? resource.FindPrimaryIdField()?.Name
            ?? FieldNames.ObjectId;
        var storageSrid = storageBinding.ReadIntOption("storageSrid")
            ?? storageBinding.ReadIntOption("srid")
            ?? resource.Spatial?.StorageCrs?.ResolveSrid()
            ?? resource.ReadSrid();

        var errors = ValidateStorageMapping(tableName, primaryKeyColumn, storageSrid);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
            {
                checks.Add(Error("storage-mapping", error));
            }
            return null;
        }

        return BuildStorageValidationMapping(storageLayerId, storageBinding, FeatureStorageMapping.FromMetadata(resource, storageBinding));
    }

    private static StorageValidationMapping BuildStorageValidationMapping(
        int storageLayerId,
        MetadataV2StorageBinding storageBinding,
        FeatureStorageMapping storage)
    {
        var usesServerFeatureTable = string.IsNullOrWhiteSpace(storageBinding.ConnectionId)
            && storage.IsManagedFeatureTable
            && !storage.IsSourceBacked;

        return new StorageValidationMapping
        {
            StorageLayerId = storageLayerId,
            TableName = storage.TableName,
            SchemaName = storage.SchemaName,
            PrimaryKeyColumn = storage.PrimaryKeyColumn,
            GeometryColumn = storage.GeometryColumn,
            StorageSrid = storage.StorageSrid,
            ConnectionId = storageBinding.ConnectionId,
            AttributesColumn = storage.AttributesColumn,
            LayerDiscriminatorColumn = storage.LayerDiscriminatorColumn,
            SqlQuery = storage.SqlQuery,
            BindingKind = usesServerFeatureTable ? StorageBindingKind.ManagedFeatureStore : StorageBindingKind.Source
        };
    }

    private static List<string> ValidateStorageMapping(
        string? tableName,
        string? primaryKeyColumn,
        int? storageSrid)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(tableName))
        {
            errors.Add("Storage table or view name cannot be empty");
        }

        if (string.IsNullOrWhiteSpace(primaryKeyColumn))
        {
            errors.Add("Storage primary key column cannot be empty");
        }

        if (storageSrid is <= 0)
        {
            errors.Add("Storage SRID must be positive when provided");
        }

        return errors;
    }

    private static ColumnInfo? FindColumn(TableInfo table, string columnName)
        => table.Columns.FirstOrDefault(column =>
            column.Name.Equals(columnName, StringComparison.Ordinal));

    private static LayerValidationResponse BuildResponse(
        int storageLayerId,
        MetadataV2Object resource,
        StorageValidationMapping? storageMapping,
        IReadOnlyCollection<LayerValidationCheck> checks)
    {
        var hasErrors = checks.Any(check => check.Severity == SeverityError);
        var hasWarnings = checks.Any(check => check.Severity == SeverityWarning);

        return new LayerValidationResponse
        {
            StorageLayerId = storageLayerId,
            LayerName = resource.Metadata.Name,
            IsValid = !hasErrors,
            Status = hasErrors ? "invalid" : hasWarnings ? "warning" : "valid",
            StorageSchema = storageMapping?.SchemaName,
            StorageTable = storageMapping?.TableName,
            CheckedAt = DateTimeOffset.UtcNow,
            Checks = checks.ToArray()
        };
    }

    private static LayerValidationCheck Pass(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityPass,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private static LayerValidationCheck Warning(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityWarning,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private static LayerValidationCheck Error(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityError,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private enum StorageBindingKind
    {
        Source,
        ManagedFeatureStore
    }

    private sealed record LayerStorageSource(
        int StorageLayerId,
        MetadataV2Object Resource,
        MetadataV2StorageBinding StorageBinding);

    private sealed record StorageValidationMapping
    {
        public required int StorageLayerId { get; init; }
        public required string TableName { get; init; }
        public string? SchemaName { get; init; }
        public required string PrimaryKeyColumn { get; init; }
        public string? GeometryColumn { get; init; }
        public int? StorageSrid { get; init; }
        public string? ConnectionId { get; init; }
        public string? AttributesColumn { get; init; }
        public string? LayerDiscriminatorColumn { get; init; }
        public MetadataV2SqlQueryBinding? SqlQuery { get; init; }
        public required StorageBindingKind BindingKind { get; init; }

        public bool IsManagedStore => BindingKind == StorageBindingKind.ManagedFeatureStore;

        public bool IsSqlQuery => SqlQuery is not null;

        public string QualifiedName =>
            string.IsNullOrWhiteSpace(SchemaName) ? TableName : $"{SchemaName}.{TableName}";
    }
}
