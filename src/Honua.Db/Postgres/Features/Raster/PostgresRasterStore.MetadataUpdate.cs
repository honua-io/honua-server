// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterStore
{
    private sealed record MetadataUpdateQuery
    {
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public required IReadOnlyList<string> SetClauses { get; init; }
        public required IReadOnlyList<(string Name, object? Value)> Parameters { get; init; }
    }

    private async Task<RasterInfo?> UpdateRasterMetadataCoreAsync(
        (int LayerId, long RasterId, RasterMetadataUpdate Update) request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.Update);
        if (!request.Update.HasAnyChange)
        {
            return await GetRasterInfoAsync(request.LayerId, request.RasterId, cancellationToken).ConfigureAwait(false);
        }

        var query = BuildMetadataUpdateQuery(request.LayerId, request.RasterId, request.Update);
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var scope = (connection, transaction);

        var updated = await ExecuteMetadataUpdateReturningAsync(scope, query, cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            PostgresRasterLog.RasterNotFound(_logger, request.LayerId, request.RasterId);
            return null;
        }

        // Newest/Oldest mosaic ordering depends on acquisition_date, while saved
        // mosaic statistics are keyed only by layer, strategy, and raster IDs.
        if (request.Update.AcquisitionDate.IsSet)
        {
            await InvalidateLayerStatisticsAsync(scope, request.LayerId, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        PostgresRasterLog.RasterMetadataUpdated(_logger, request.LayerId, request.RasterId);
        return updated;
    }

    private static MetadataUpdateQuery BuildMetadataUpdateQuery(int layerId, long rasterId, RasterMetadataUpdate update)
    {
        var (setClauses, parameters) = BuildMetadataUpdateClauses(update);
        return new MetadataUpdateQuery
        {
            LayerId = layerId,
            RasterId = rasterId,
            SetClauses = setClauses,
            Parameters = parameters,
        };
    }

    private static (List<string> SetClauses, List<(string Name, object? Value)> Parameters) BuildMetadataUpdateClauses(
        RasterMetadataUpdate update)
    {
        var setClauses = new List<string>();
        var parameters = new List<(string Name, object? Value)>();

        if (update.Name is { } name)
        {
            setClauses.Add("name = @name");
            parameters.Add(("@name", name));
        }

        if (update.Description.IsSet)
        {
            setClauses.Add("description = @description");
            parameters.Add(("@description", update.Description.Value));
        }

        if (update.AcquisitionDate.IsSet)
        {
            setClauses.Add("acquisition_date = @acquisitionDate");
            parameters.Add(("@acquisitionDate", update.AcquisitionDate.Value?.UtcDateTime));
        }

        return (setClauses, parameters);
    }

    private async Task<RasterInfo?> ExecuteMetadataUpdateReturningAsync(
        (DbConnection Connection, DbTransaction Transaction) scope,
        MetadataUpdateQuery query,
        CancellationToken cancellationToken)
    {
        await using var command = scope.Connection.CreateCommand();
        command.Transaction = scope.Transaction;
#pragma warning disable S2077 // Table name is validated by SchemaSearchPath and SET clauses are constant literals; values are parameterized.
        command.CommandText = $"""
            UPDATE {_rasterDataTable}
            SET {string.Join(", ", query.SetClauses)}
            WHERE layer_id = @layerId AND id = @rasterId
            RETURNING {RasterHeaderSelectColumns()}
            """;
#pragma warning restore S2077
        AddParameter(command, "@layerId", query.LayerId);
        AddParameter(command, "@rasterId", query.RasterId);
        foreach (var (parameterName, value) in query.Parameters)
        {
            AddNullableParameter(command, parameterName, value);
        }

        var rows = await ReadRasterInfosAsync(command, cancellationToken).ConfigureAwait(false);
        return rows is [var info, ..] ? info : null;
    }

    private string InvalidateLayerStatisticsSql()
        => $"""
            DELETE FROM {_rasterLayerStatisticsTable}
            WHERE layer_id = @layerId
            """;

    private async Task InvalidateLayerStatisticsAsync(
        (DbConnection Connection, DbTransaction Transaction) scope,
        int layerId,
        CancellationToken cancellationToken)
    {
        const string SavepointName = "invalidate_layer_statistics";
        await ExecuteTransactionStatementAsync(scope, $"SAVEPOINT {SavepointName}", cancellationToken).ConfigureAwait(false);
        try
        {
            await using var deleteCommand = scope.Connection.CreateCommand();
            deleteCommand.Transaction = scope.Transaction;
            deleteCommand.CommandText = InvalidateLayerStatisticsSql();
            AddParameter(deleteCommand, "@layerId", layerId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteTransactionStatementAsync(scope, $"RELEASE SAVEPOINT {SavepointName}", cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            await ExecuteTransactionStatementAsync(scope, $"ROLLBACK TO SAVEPOINT {SavepointName}", cancellationToken).ConfigureAwait(false);
            await ExecuteTransactionStatementAsync(scope, $"RELEASE SAVEPOINT {SavepointName}", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteTransactionStatementAsync(
        (DbConnection Connection, DbTransaction Transaction) scope,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = scope.Connection.CreateCommand();
        command.Transaction = scope.Transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
