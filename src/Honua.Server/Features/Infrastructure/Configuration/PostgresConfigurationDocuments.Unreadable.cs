// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.ControlPlane;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed partial class PostgresConfigurationDocuments
{
    // Decrypts every document of the kinds, so an operator learns of a lost setting before a request needs it.
    public Task<IReadOnlyList<ConfigurationDocumentKey>> FindUnreadableAsync(
        IReadOnlyCollection<string> kinds, CancellationToken cancellationToken)
        => database.ExecuteAsync<IReadOnlyList<ConfigurationDocumentKey>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT kind, key, revision, payload FROM {_documents} WHERE kind = ANY(@kinds) ORDER BY kind, key", connection);
            command.Parameters.AddWithValue("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text, kinds.ToArray());
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var unreadable = new List<ConfigurationDocumentKey>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var slot = new ProtectedDocumentSlot(reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
                if (!CanUnprotect(slot, reader.GetFieldValue<byte[]>(3)))
                {
                    unreadable.Add(new(slot.Kind, slot.Key));
                }
            }

            return unreadable;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private bool CanUnprotect(ProtectedDocumentSlot slot, byte[] payload)
    {
        try
        {
            UnprotectPayload(slot, payload);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
