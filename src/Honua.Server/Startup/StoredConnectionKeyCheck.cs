// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.Security.Abstractions;

namespace Honua.Server.Startup;

// The encryption self-test only round-trips fresh ciphertext, so a master key or salt that differs
// from the one that encrypted the stored connections passes it. Decrypting every stored connection
// catches that, including a restore that mixes readable and unreadable rows, before the server reports Ready.
internal static class StoredConnectionKeyCheck
{
    internal const string RefusalMessage =
        "Stored database connections cannot be decrypted with the configured "
        + "'Security:ConnectionEncryption:MasterKey' and 'Security:ConnectionEncryption:Salt'. "
        + "Restore the master key and salt that were in use when the database was backed up.";

    // Returns the refusal message, or null when every stored connection is readable or none are stored.
    public static async Task<string?> FindRefusalAsync(
        ISecureConnectionRegistry registry, IConnectionEncryptionService encryption)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(encryption);

        var connections = await registry.GetAllConnectionsAsync().ConfigureAwait(false);
        try
        {
            foreach (var connection in connections.Where(connection => connection.ConnectionStringEncrypted is { Length: > 0 }))
            {
                await encryption.DecryptConnectionStringAsync(connection.ConnectionStringEncrypted!, connection.EncryptionKeyVersion)
                    .ConfigureAwait(false);
            }

            return null;
        }
        catch (CryptographicException)
        {
            return RefusalMessage;
        }
    }
}
