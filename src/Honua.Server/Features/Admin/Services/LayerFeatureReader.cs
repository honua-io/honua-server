// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Server.Features.Admin.Services;

internal sealed record LayerFeatureSource(string TableName)
{
    public string? SchemaName { get; init; }

    public string? LayerDiscriminatorColumn { get; init; }

    public required int StorageLayerId { get; init; }
}

internal sealed record LayerFeatureRead(string? Failure = null)
{
    public bool FoundNone { get; init; }

    // A lock or a slow answer can end by itself; a refusal does not.
    public bool Refused { get; init; }
}

internal interface ILayerFeatureReader
{
    Task<LayerFeatureRead> ReadFirstAsync(DbConnection openConnection, LayerFeatureSource source, CancellationToken cancellationToken);
}

// Asks for one feature, the way a request would. It never waits long for a lock and never reads a whole table.
internal sealed class PostgresLayerFeatureReader : ILayerFeatureReader
{
    private const string Limits = "SET LOCAL lock_timeout = '1s'; SET LOCAL statement_timeout = '5s';";

    public async Task<LayerFeatureRead> ReadFirstAsync(
        DbConnection openConnection,
        LayerFeatureSource source,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await openConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = openConnection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = Limits;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            command.CommandText = FindsNoneSql(source);
            return new LayerFeatureRead { FoundNone = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true };
        }
        catch (PostgresException ex) when (!StartupDatabaseResilience.IsTransientDatabaseConnectivityError(ex)
            && !cancellationToken.IsCancellationRequested)
        {
            return new LayerFeatureRead(Describe(ex))
            {
                Refused = ex.SqlState is not (PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled),
            };
        }
    }

    // A row security policy can hide every row from the server's role, so an empty answer then says nothing about the table.
    private static string FindsNoneSql(LayerFeatureSource source)
    {
        var table = string.IsNullOrWhiteSpace(source.SchemaName)
            ? SqlIdentifier.QuoteIdentifier(source.TableName)
            : $"{SqlIdentifier.QuoteIdentifier(source.SchemaName)}.{SqlIdentifier.QuoteIdentifier(source.TableName)}";
        var ofLayer = string.IsNullOrWhiteSpace(source.LayerDiscriminatorColumn)
            ? ""
            : FormattableString.Invariant($" WHERE {SqlIdentifier.QuoteIdentifier(source.LayerDiscriminatorColumn)} = {source.StorageLayerId}");
        var tableLiteral = table.Replace("'", "''", StringComparison.Ordinal);
        return $"SELECT NOT EXISTS (SELECT 1 FROM {table}{ofLayer}) AND NOT row_security_active('{tableLiteral}')";
    }

    private static string Describe(PostgresException failure) => failure.SqlState switch
    {
        PostgresErrorCodes.LockNotAvailable => "another database session holds a lock on its table",
        PostgresErrorCodes.QueryCanceled => "its table did not return one feature within 5 seconds",
        PostgresErrorCodes.InsufficientPrivilege => "the server's database role may not read its table",
        _ => $"the database refused the read with {StartupDatabaseResilience.DescribeFailureClass(failure)}",
    };
}
