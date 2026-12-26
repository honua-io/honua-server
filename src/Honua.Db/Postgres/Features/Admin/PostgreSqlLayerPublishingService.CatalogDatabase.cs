// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Admin;

// A source table in another database is only read. Everything Honua keeps about the layer published from it (the
// layer, its fields, its service and extents) lives in the server's metadata database, so a login that may only
// read the source tables can publish them. A source in the server's own database keeps one connection for both.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string ForeignSourceNeedsConnectionMessage =
        "A table in another database is published through its registered connection.";

    // The catalog opened for a source in another database, through that source's registered connection.
    private sealed record ForeignCatalog(Guid SourceConnectionId, DbConnection Connection);

    private enum SourceOwnership
    {
        Borrowed,
        Owned
    }

    // Source holds the source table and Catalog the layer catalog; they are one connection when the source is in the
    // server's own database.
    private sealed class PublicationDatabases : IAsyncDisposable
    {
        private readonly DbConnection? _foreignCatalogConnection;
        private readonly NpgsqlConnection? _ownedSource;

        public PublicationDatabases(
            NpgsqlConnection source, ForeignCatalog? foreignCatalog = null, SourceOwnership ownership = SourceOwnership.Borrowed)
        {
            Source = source;
            _ownedSource = ownership == SourceOwnership.Owned ? source : null;
            _foreignCatalogConnection = foreignCatalog?.Connection;
            Catalog = foreignCatalog?.Connection.RequireNpgsqlConnection() ?? source;
            ForeignConnectionId = foreignCatalog?.SourceConnectionId;
        }

        public NpgsqlConnection Source { get; }

        public NpgsqlConnection Catalog { get; }

        public Guid? ForeignConnectionId { get; }

        // Set when the source is read inside a transaction the caller already holds.
        public NpgsqlTransaction? EnclosingTransaction { get; init; }

        // The table layers are published from, when the source is a staging table that is about to replace it.
        public string? PublishedTable { get; init; }

        public bool SourceIsCatalog => ForeignConnectionId is null;

        public LayerSource SourceIn(NpgsqlTransaction sourceTransaction) => new(sourceTransaction, ForeignConnectionId);

        public async Task<PublicationTransactions> BeginAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
        {
            var catalog = await Catalog.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
            if (SourceIsCatalog)
            {
                return new PublicationTransactions(catalog, SourceIn(catalog));
            }

            try
            {
                var source = await Source.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
                return new PublicationTransactions(catalog, SourceIn(source));
            }
            catch
            {
                await catalog.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_foreignCatalogConnection is not null)
            {
                await _foreignCatalogConnection.DisposeAsync().ConfigureAwait(false);
            }

            if (_ownedSource is not null)
            {
                await _ownedSource.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // The transaction source SQL runs in, and the registered connection of a source in another database.
    private sealed record LayerSource(NpgsqlTransaction Transaction, Guid? ForeignConnectionId)
    {
        public NpgsqlConnection Connection => Transaction.Connection!;

        public bool SourceIsCatalog => ForeignConnectionId is null;

        // A layer's catalog row names the connection of a source in another database; a layer over this database's
        // tables names none. Only the layers over this source are read through it.
        public bool Holds(Guid? layerSourceConnectionId) => layerSourceConnectionId == ForeignConnectionId;
    }

    // Only the catalog transaction is committed: a source in another database is never written.
    private sealed class PublicationTransactions(NpgsqlTransaction catalog, LayerSource source) : IAsyncDisposable
    {
        public NpgsqlTransaction Catalog { get; } = catalog;

        public LayerSource Source { get; } = source;

        public async ValueTask DisposeAsync()
        {
            if (!Source.SourceIsCatalog)
            {
                await Source.Transaction.DisposeAsync().ConfigureAwait(false);
            }

            await Catalog.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<PublicationDatabases> OpenPublicationDatabasesAsync(
        string connectionString, Guid? connectionId, CancellationToken cancellationToken)
    {
        var source = new NpgsqlConnection(connectionString);
        try
        {
            await source.OpenAsync(cancellationToken).ConfigureAwait(false);
            var foreignCatalog = await OpenForeignCatalogAsync(source, connectionId, cancellationToken).ConfigureAwait(false);
            return new PublicationDatabases(source, foreignCatalog, SourceOwnership.Owned);
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<PublicationDatabases> AttachCatalogAsync(
        NpgsqlConnection source, Guid? connectionId, CancellationToken cancellationToken)
        => new(source, await OpenForeignCatalogAsync(source, connectionId, cancellationToken).ConfigureAwait(false));

    private async Task<ForeignCatalog?> OpenForeignCatalogAsync(
        NpgsqlConnection source, Guid? connectionId, CancellationToken cancellationToken)
    {
        if (_managedConnectionProvider is null || _serverFeatureTable is null ||
            await _serverFeatureTable.IsServerDatabaseAsync(source, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var foreignConnectionId = connectionId
            ?? throw new LayerPublishingException(LayerPublishingErrorKind.Validation, ForeignSourceNeedsConnectionMessage);
        var catalog = await _managedConnectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new ForeignCatalog(foreignConnectionId, catalog);
    }

    private sealed record LayersOnRoute(Guid? ForeignConnectionId, IReadOnlyCollection<int> LayerIds);

    // A route through one connection reaches only the layers over that connection's database.
    private async Task RequireLayersOnRouteAsync(
        NpgsqlTransaction catalogTransaction, LayersOnRoute route, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT EXISTS (
                SELECT 1 FROM {LayersTable}
                WHERE layer_id = ANY(@layerIds) AND source_connection_id IS DISTINCT FROM @sourceConnectionId)
            """,
            catalogTransaction.Connection,
            catalogTransaction);
        command.Parameters.AddWithValue("@layerIds", route.LayerIds.ToArray());
        AddSourceConnectionParameter(command, route.ForeignConnectionId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.NotFound, "The requested resource was not found.");
        }
    }

    // Matches the catalog rows of layers over this source: NULL for the server's own database.
    private static void AddSourceConnectionParameter(NpgsqlCommand command, Guid? foreignConnectionId)
        => command.Parameters.Add(new NpgsqlParameter("@sourceConnectionId", NpgsqlDbType.Uuid)
        {
            Value = foreignConnectionId is { } connectionId ? connectionId : DBNull.Value
        });
}
