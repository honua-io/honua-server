// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;

namespace Honua.Db.Postgres.Features.Attachments;

internal sealed partial class PostgresAttachmentStore
{
    // Removes every attachment of deleted layers, then their stored files. Returns the rows removed.
    public async Task<int> DeleteLayerAttachmentsAsync(
        IReadOnlyCollection<int> layerIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layerIds);
        if (layerIds.Count == 0)
        {
            return 0;
        }

        var blobs = new List<DeletedAttachmentBlob>();
        await using (var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            var tables = await ResolveTablesAsync(connection, null, false, cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                $"DELETE FROM {tables.Attachments} WHERE layer_id = ANY($1) RETURNING layer_id, feature_id, storage_path",
                connection);
            command.Parameters.AddWithValue(layerIds.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                blobs.Add(new DeletedAttachmentBlob(
                    reader.GetInt32(0), reader.GetInt64(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2)));
            }
        }

        await DeleteBlobsAsync(blobs, cancellationToken).ConfigureAwait(false);
        return blobs.Count;
    }
}
