// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class PostgresFeatureLayerCopyService
{
    private static string ResolveTableName(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return "gp_copy_" + Guid.NewGuid().ToString("N");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(operationId));
        return "gp_copy_" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private sealed record CopyTableSetup
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required int SourceLayerId { get; init; }
        public required string OperationId { get; init; }
        public string? TenantId { get; init; }
    }

    private sealed record PreparedCopyTable(
        FeatureLayerCopyResult? Existing,
        (IAsyncDisposable Owner, NpgsqlConnection Connection, string Schema, string Table, string ConnectionString)? Created);

    private async Task<PreparedCopyTable> PrepareCopyTableAsync(
        CopyTableSetup setup,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(setup.OperationId)
            && await TryGetExistingCopyAsync(setup, cancellationToken).ConfigureAwait(false) is { } existingCopy)
        {
            return new PreparedCopyTable(existingCopy, null);
        }

        var table = ResolveTableName(setup.OperationId);
        var connectionOwner = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = connectionOwner.RequireNpgsqlConnection();
            var schema = await ResolveTargetSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            var connectionString = new NpgsqlConnectionStringBuilder(connections.GetConnectionString())
            {
                SearchPath = schema + ",public"
            }.ConnectionString;
            if (!string.IsNullOrWhiteSpace(setup.OperationId)
                && await ImportTableOwnership.ExistsAsync(connection, schema, table, cancellationToken).ConfigureAwait(false))
            {
                await CleanupAsync(connectionString, schema, table, cancellationToken).ConfigureAwait(false);
            }

            return new PreparedCopyTable(null, (connectionOwner, connection, schema, table, connectionString));
        }
        catch
        {
            await connectionOwner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<FeatureLayerCopyResult?> TryGetExistingCopyAsync(
        CopyTableSetup request,
        CancellationToken cancellationToken)
    {
        var existingResource = FindCopiedResource(request);
        if (existingResource is null)
        {
            return null;
        }

        var publication = ResolveAuthorizedPublication(request, existingResource);
        var layerId = request.Snapshot.ResolveStorageLayerId(publication, existingResource);
        if (layerId is not { } resolvedLayerId)
        {
            return null;
        }

        var srid = existingResource.Spatial?.SpatialReference?.ResolveSrid()
            ?? throw new InvalidOperationException("Existing copied layer has no spatial reference.");
        var service = request.Snapshot.Index.ServicesById[publication.ServiceId];
        var shouldEnable = !request.Snapshot.IsRoutable(publication);
        return await ReadExistingCopyResultAsync(
            (resolvedLayerId, srid, service.Metadata.Name, shouldEnable),
            cancellationToken).ConfigureAwait(false);
    }

    private static MetadataV2Object? FindCopiedResource(CopyTableSetup request)
    {
        var sourceKey = request.SourceLayerId.ToString(CultureInfo.InvariantCulture);
        return request.Snapshot.Graph.Resources.FirstOrDefault(r =>
            r.Type == MetadataV2ObjectType.FeatureDataset
            && r.Metadata.Annotations.TryGetValue("gp.processId", out var processId)
            && string.Equals(processId, "data-management.copy-features", StringComparison.Ordinal)
            && r.Metadata.Annotations.TryGetValue("gp.operationId", out var existingOperationId)
            && string.Equals(existingOperationId, request.OperationId, StringComparison.Ordinal)
            && r.Metadata.Annotations.TryGetValue("gp.sourceLayerId", out var existingSourceId)
            && string.Equals(existingSourceId, sourceKey, StringComparison.Ordinal));
    }

    private static MetadataV2Layer ResolveAuthorizedPublication(
        CopyTableSetup request,
        MetadataV2Object existingResource)
    {
        var publication = request.Snapshot.Graph.Publications.FirstOrDefault(p =>
            p.ResourceId == existingResource.Metadata.Id && request.Snapshot.IsRoutable(p))
            ?? request.Snapshot.Graph.Publications.FirstOrDefault(p => p.ResourceId == existingResource.Metadata.Id);
        if (publication is null
            || !request.Snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
            || !MetadataV2TenantVisibility.IsVisibleToTenant(publication, existingResource, service, request.TenantId))
        {
            throw new UnauthorizedAccessException("Existing copied layer is not accessible to the submitting tenant.");
        }

        return publication;
    }

    private async Task<FeatureLayerCopyResult?> ReadExistingCopyResultAsync(
        (int LayerId, int Srid, string ServiceName, bool ShouldEnable) target,
        CancellationToken cancellationToken)
    {
        await using var connectionOwner = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = connectionOwner.RequireNpgsqlConnection();
        var tableLocation = await LookupLayerTableAsync(connection, target.LayerId, cancellationToken).ConfigureAwait(false);
        if (tableLocation is not { } location)
        {
            return null;
        }

        if (target.ShouldEnable)
        {
            var connectionString = new NpgsqlConnectionStringBuilder(connections.GetConnectionString())
            {
                SearchPath = location.Schema + ",public"
            }.ConnectionString;
            await publisher.SetLayerEnabledAsync(
                connectionString, target.LayerId, target.ServiceName, true, cancellationToken).ConfigureAwait(false);
        }

        var qualified = SqlIdentifier.QuoteIdentifier(location.Schema) + "." + SqlIdentifier.QuoteIdentifier(location.Table);
        await using var countCommand = new NpgsqlCommand($"SELECT COUNT(*) FROM {qualified}", connection);
        var count = Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return new FeatureLayerCopyResult(target.LayerId, count, target.Srid);
    }

    private async Task<(string Schema, string Table)?> LookupLayerTableAsync(
        NpgsqlConnection connection,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var lookup = new NpgsqlCommand(
            $"SELECT table_schema, table_name FROM {_layersTable} WHERE layer_id = @layerId", connection);
        lookup.Parameters.AddWithValue("layerId", layerId);
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetString(0), reader.GetString(1))
            : null;
    }
}
