// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using Honua.ControlPlane;
using Npgsql;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed partial class PostgresConfigurationDocuments
{
    // Decrypts every document so an operator learns of a lost setting before a request needs it.
    public Task<IReadOnlyList<ConfigurationDocumentKey>> FindUnreadableAsync(CancellationToken cancellationToken)
        => database.ExecuteAsync<IReadOnlyList<ConfigurationDocumentKey>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"SELECT kind, key, revision, payload FROM {_documents} ORDER BY kind, key", connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var unreadable = new List<ConfigurationDocumentKey>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var slot = new ProtectedDocumentSlot(reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
                if (!CanRead(slot, reader.GetFieldValue<byte[]>(3)))
                {
                    unreadable.Add(new(slot.Kind, slot.Key));
                }
            }

            return unreadable;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    private bool CanRead(ProtectedDocumentSlot slot, byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(UnprotectPayload(slot, payload));
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return false;
        }
    }
}
