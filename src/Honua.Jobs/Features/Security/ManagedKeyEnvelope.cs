// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Honua.ControlPlane.Security;

internal interface IManagedWrappingKey
{
    Task<byte[]> WrapAsync(byte[] plaintext, string purpose, string? connectionId, CancellationToken cancellationToken);

    Task<byte[]> UnwrapAsync(byte[] ciphertext, string purpose, string? connectionId, CancellationToken cancellationToken);
}

internal sealed class ManagedKeyEnvelope(IManagedWrappingKey wrappingKey)
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int PrefixLength = sizeof(byte) + sizeof(int);
    private const int MaxWrappedKeyLength = 16 * 1024;
    private const byte Version = 1;

    public async Task<byte[]> EncryptAsync(
        byte[] plaintext, string purpose, string? connectionId = null, CancellationToken cancellationToken = default)
    {
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        try
        {
            var wrapped = await wrappingKey.WrapAsync(key, purpose, connectionId, cancellationToken).ConfigureAwait(false);
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
            {
                throw new CryptographicException("The managed wrapping key returned an invalid envelope.");
            }

            var result = new byte[PrefixLength + wrapped.Length + NonceLength + TagLength + plaintext.Length];
            result[0] = Version;
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1), wrapped.Length);
            wrapped.CopyTo(result, PrefixLength);
            var nonceOffset = PrefixLength + wrapped.Length;
            var tagOffset = nonceOffset + NonceLength;
            var ciphertextOffset = tagOffset + TagLength;
            RandomNumberGenerator.Fill(result.AsSpan(nonceOffset, NonceLength));
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(result.AsSpan(nonceOffset, NonceLength), plaintext, result.AsSpan(ciphertextOffset),
                result.AsSpan(tagOffset, TagLength), GetContext(purpose, connectionId));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<byte[]> DecryptAsync(
        byte[] envelope, string purpose, string? connectionId = null, CancellationToken cancellationToken = default)
    {
        if (envelope.Length < PrefixLength || envelope[0] != Version)
        {
            throw new CryptographicException("Unsupported managed key envelope.");
        }

        var wrappedLength = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(1));
        if (wrappedLength is < 1 or > MaxWrappedKeyLength ||
            envelope.Length < PrefixLength + wrappedLength + NonceLength + TagLength)
        {
            throw new CryptographicException("Malformed managed key envelope.");
        }

        var key = await wrappingKey.UnwrapAsync(envelope.AsSpan(PrefixLength, wrappedLength).ToArray(),
            purpose, connectionId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (key.Length != KeyLength)
            {
                throw new CryptographicException("The managed wrapping key returned an invalid data key.");
            }

            var nonceOffset = PrefixLength + wrappedLength;
            var tagOffset = nonceOffset + NonceLength;
            var ciphertextOffset = tagOffset + TagLength;
            var result = new byte[envelope.Length - ciphertextOffset];
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(envelope.AsSpan(nonceOffset, NonceLength), envelope.AsSpan(ciphertextOffset),
                envelope.AsSpan(tagOffset, TagLength), result, GetContext(purpose, connectionId));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task VerifyAsync(string purpose, string? connectionId, CancellationToken cancellationToken)
    {
        var challenge = RandomNumberGenerator.GetBytes(KeyLength);
        try
        {
            var ciphertext = await EncryptAsync(challenge, purpose, connectionId, cancellationToken).ConfigureAwait(false);
            var plaintext = await DecryptAsync(ciphertext, purpose, connectionId, cancellationToken).ConfigureAwait(false);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(plaintext, challenge))
                {
                    throw new CryptographicException("Managed key verification failed.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(challenge);
        }
    }

    internal static byte[] GetContext(string purpose, string? connectionId)
        => Encoding.UTF8.GetBytes(connectionId is null ? purpose : $"{purpose}\n{connectionId}");
}

// This process-local key is used only by development and in-process test hosts.
internal sealed class EphemeralWrappingKey : IManagedWrappingKey
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    public Task<byte[]> WrapAsync(byte[] plaintext, string purpose, string? connectionId, CancellationToken cancellationToken)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        return Task.FromResult(aes.EncryptKeyWrapPadded(plaintext));
    }

    public Task<byte[]> UnwrapAsync(byte[] ciphertext, string purpose, string? connectionId, CancellationToken cancellationToken)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        return Task.FromResult(aes.DecryptKeyWrapPadded(ciphertext));
    }

}
