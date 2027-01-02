// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Npgsql;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class LayerValidationService
{
    internal const string SqlQueryCheckCode = "sql-query";

    private static readonly HashSet<string> SqlQueryDriftSqlStates = new(StringComparer.Ordinal)
    {
        "42601",
        "42702",
        "42703",
        "42704",
        "42725",
        "42804",
        "42809",
        "42846",
        "42883",
        "42P01",
        "42P02",
        "42P10",
        "42P18",
    };

    private async Task<(TableInfo? Table, LayerValidationCheck? Error)> IntrospectSqlQueryAsync(
        DbConnection connection,
        StorageValidationMapping storageMapping,
        CancellationToken cancellationToken)
    {
        var request = new SqlQueryIntrospectionRequest(
            storageMapping.SqlQuery!,
            storageMapping.PrimaryKeyColumn,
            storageMapping.GeometryColumn)
        {
            SchemaOnly = true,
        };
        try
        {
            var result = await RunSqlQueryIntrospectionAsync(connection, request, cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                return (null, Error(TableDiscoveryCheckCode, "SQL query introspection requires a PostgreSQL connection.", storageMapping.QualifiedName));
            }

            return (ToSqlQueryTableInfo(storageMapping, result), null);
        }
        catch (LayerPublishingException ex)
        {
            LogSqlQueryIntrospectionFailed(storageMapping.StorageLayerId, storageMapping.ConnectionId, ex);
            return (null, ClassifySqlQueryIntrospectionError(ex, storageMapping));
        }
        catch (Exception ex) when (IsExternalDatabaseFailure(ex) && !string.IsNullOrWhiteSpace(storageMapping.ConnectionId))
        {
            LogExternalTableReadFailed(storageMapping.StorageLayerId, storageMapping.ConnectionId!, ex);
            return (null, Error(TableDiscoveryCheckCode, "Tables on the mapped external storage connection could not be read.", storageMapping.ConnectionId, null));
        }
    }

    private static LayerValidationCheck ClassifySqlQueryIntrospectionError(
        LayerPublishingException exception,
        StorageValidationMapping storageMapping)
        => exception.InnerException is PostgresException pgEx && !SqlQueryDriftSqlStates.Contains(pgEx.SqlState)
            ? Error(
                TableDiscoveryCheckCode,
                "Mapped SQL query could not be introspected due to a transient or execution database failure.",
                storageMapping.QualifiedName)
            : Error(
                SqlQueryCheckCode,
                "Mapped SQL query could not be validated against its backing storage.",
                storageMapping.QualifiedName);

    private async Task<SqlQueryIntrospectionResult?> RunSqlQueryIntrospectionAsync(
        DbConnection connection,
        SqlQueryIntrospectionRequest request,
        CancellationToken cancellationToken)
    {
        if (sqlQueryIntrospector is not null)
        {
            return await sqlQueryIntrospector(connection, request, cancellationToken).ConfigureAwait(false);
        }

        return connection is NpgsqlConnection npgsqlConnection
            ? await PostgreSqlSqlQueryIntrospectionService
                .IntrospectAsync(npgsqlConnection, request, cancellationToken)
                .ConfigureAwait(false)
            : null;
    }

    private static TableInfo ToSqlQueryTableInfo(
        StorageValidationMapping storageMapping,
        SqlQueryIntrospectionResult result)
        => new()
        {
            Schema = storageMapping.SchemaName ?? string.Empty,
            Table = storageMapping.TableName,
            GeometryColumn = result.GeometryColumn?.Name,
            Srid = storageMapping.StorageSrid,
            IsGeography = result.IsGeography,
            Columns = result.Columns,
        };

    private static StorageValidationMapping? ResolveSqlQueryStorageMapping(
        LayerStorageSource source,
        List<LayerValidationCheck> checks)
    {
        var (storageLayerId, resource, storageBinding) = source;
        var sqlQuery = storageBinding.SqlQuery;
        if (sqlQuery is null || !IsSqlQueryDefinitionValid(sqlQuery))
        {
            checks.Add(Error(SqlQueryCheckCode, "Mapped SQL query binding is invalid."));
            return null;
        }

        try
        {
            return BuildStorageValidationMapping(storageLayerId, storageBinding, FeatureStorageMapping.FromMetadata(resource, storageBinding));
        }
        catch (InvalidOperationException)
        {
            checks.Add(Error(SqlQueryCheckCode, "Mapped SQL query storage mapping is invalid."));
            return null;
        }
    }

    private static bool IsSqlQueryDefinitionValid(MetadataV2SqlQueryBinding sqlQuery)
    {
        try
        {
            _ = PostgreSqlSqlQueryIntrospectionService.CompileAndValidateDefaults(sqlQuery);
            return true;
        }
        catch (LayerPublishingException)
        {
            return false;
        }
    }
}
