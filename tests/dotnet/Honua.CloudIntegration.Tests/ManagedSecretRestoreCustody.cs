// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.ControlPlane.Security;

namespace Honua.CloudIntegration.Tests;

internal sealed class ManagedSecretRestoreCustody : IDisposable
{
    public RetainedKey Ring { get; } = new();

    public RetainedKey Connections { get; } = new();

    public Keys Open() => new(Ring.Open(), Connections.Open());

    public void Dispose()
    {
        Ring.Dispose();
        Connections.Dispose();
    }

    internal sealed record Keys(IManagedWrappingKey Ring, IManagedWrappingKey Connections);

    // Models a key service that retains managed key versions independently of the database.
    // Each handle represents a separate workload credential session.
    internal sealed class RetainedKey : IDisposable
    {
        private readonly List<byte[]> _keys = [RandomNumberGenerator.GetBytes(32)];

        public HashSet<byte> DecryptedVersions { get; } = [];

        public IManagedWrappingKey Open() => new Handle(this);

        public IManagedWrappingKey OpenDenied() => new DeniedHandle();

        public void Rotate() => _keys.Add(RandomNumberGenerator.GetBytes(32));

        public void Dispose()
        {
            foreach (var key in _keys)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private sealed class Handle(RetainedKey custody) : IManagedWrappingKey
        {
            public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var version = checked((byte)custody._keys.Count);
                using var algorithm = Aes.Create();
                algorithm.Key = custody._keys[version - 1];
                return Task.FromResult<byte[]>([version, .. algorithm.EncryptKeyWrapPadded(plaintext)]);
            }

            public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var version = ciphertext[0];
                using var algorithm = Aes.Create();
                algorithm.Key = custody._keys[version - 1];
                var plaintext = algorithm.DecryptKeyWrapPadded(ciphertext.AsSpan(1));
                custody.DecryptedVersions.Add(version);
                return Task.FromResult(plaintext);
            }
        }

        private sealed class DeniedHandle : IManagedWrappingKey
        {
            public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context,
                CancellationToken cancellationToken)
                => Task.FromException<byte[]>(new CryptographicException("The workload identity cannot access this key."));

            public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context,
                CancellationToken cancellationToken)
                => Task.FromException<byte[]>(new CryptographicException("The workload identity cannot access this key."));
        }
    }
}
