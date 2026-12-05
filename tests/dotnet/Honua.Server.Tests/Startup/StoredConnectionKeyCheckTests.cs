// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Startup;

public sealed class StoredConnectionKeyCheckTests
{
    [UnitTest]
    public async Task FindRefusalAsync_StoredConnectionEncryptedUnderAnotherKey_RefusesNamingTheSettings()
    {
        var registry = await RegistryWithStoredConnectionAsync();

        var refusal = await StoredConnectionKeyCheck.FindRefusalAsync(registry, new FixedKeyEncryption(decrypts: false));

        refusal.Should().Contain("Security:ConnectionEncryption:MasterKey")
            .And.Contain("Security:ConnectionEncryption:Salt");
    }

    [UnitTest]
    public async Task FindRefusalAsync_StoredConnectionReadableWithTheConfiguredKey_Passes()
    {
        var registry = await RegistryWithStoredConnectionAsync();

        (await StoredConnectionKeyCheck.FindRefusalAsync(registry, new FixedKeyEncryption(decrypts: true)))
            .Should().BeNull();
    }

    [UnitTest]
    public async Task FindRefusalAsync_NoStoredConnections_PassesWithoutDecrypting()
    {
        var encryption = new FixedKeyEncryption(decrypts: false);

        (await StoredConnectionKeyCheck.FindRefusalAsync(new InMemorySecureConnectionRegistry(), encryption))
            .Should().BeNull();
        encryption.DecryptAttempts.Should().Be(0);
    }

    private static async Task<InMemorySecureConnectionRegistry> RegistryWithStoredConnectionAsync()
    {
        var registry = new InMemorySecureConnectionRegistry();
        await registry.CreateConnectionAsync(new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = "warehouse",
            Provider = "postgis",
            ConnectionStringEncrypted = [1, 2, 3],
            EncryptionKeyVersion = 1,
        });
        return registry;
    }

    private sealed class FixedKeyEncryption(bool decrypts) : IConnectionEncryptionService
    {
        public int DecryptAttempts { get; private set; }

        public Task<string> DecryptConnectionStringAsync(byte[] encryptedData, int keyVersion)
        {
            DecryptAttempts++;
            return decrypts
                ? Task.FromResult("Host=warehouse")
                : throw new CryptographicException("Connection string decryption failed - invalid data or key");
        }

        public Task<byte[]> EncryptConnectionStringAsync(string connectionString) => throw new NotSupportedException();

        public Task<int> GetCurrentKeyVersionAsync() => Task.FromResult(1);

        public Task<int> RotateKeyAsync() => throw new NotSupportedException();

        public Task<bool> ValidateEncryptionAsync() => Task.FromResult(true);
    }
}
