// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Honua.ControlPlane.Security;

internal readonly record struct ManagedKeyContext(string Purpose, string? ConnectionId = null, string? TenantId = null)
{
    public byte[] GetAssociatedData()
    {
        if (TenantId is not null)
        {
            return Encoding.UTF8.GetBytes($"{Purpose}\n{ConnectionId ?? string.Empty}\nt:{TenantId.Length}:{TenantId}");
        }

        return Encoding.UTF8.GetBytes(ConnectionId is null ? Purpose : $"{Purpose}\n{ConnectionId}");
    }
}

internal interface IManagedWrappingKey
{
    Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken);

    Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken);
}

internal sealed class ManagedKeyEnvelope(IManagedWrappingKey wrappingKey)
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int PrefixLength = sizeof(byte) + sizeof(int);
    private const int MaxWrappedKeyLength = 16 * 1024;
    private const byte LegacyVersion = 1;
    private const byte TenantBoundVersion = 2;

    public async Task<byte[]> EncryptAsync(
        byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken = default)
    {
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        try
        {
            var wrapped = await wrappingKey.WrapAsync(key, context, cancellationToken).ConfigureAwait(false);
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
            {
                throw new CryptographicException("The managed wrapping key returned an invalid envelope.");
            }

            var result = new byte[PrefixLength + wrapped.Length + NonceLength + TagLength + plaintext.Length];
            result[0] = context.TenantId is null ? LegacyVersion : TenantBoundVersion;
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1), wrapped.Length);
            wrapped.CopyTo(result, PrefixLength);
            var nonceOffset = PrefixLength + wrapped.Length;
            var tagOffset = nonceOffset + NonceLength;
            var ciphertextOffset = tagOffset + TagLength;
            RandomNumberGenerator.Fill(result.AsSpan(nonceOffset, NonceLength));
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(result.AsSpan(nonceOffset, NonceLength), plaintext, result.AsSpan(ciphertextOffset),
                result.AsSpan(tagOffset, TagLength), context.GetAssociatedData());
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private readonly record struct EnvelopeHeader(int WrappedLength, ManagedKeyContext Context);

    private static EnvelopeHeader ParseHeader(byte[] envelope, ManagedKeyContext context)
    {
        if (envelope.Length < PrefixLength || envelope[0] is not (LegacyVersion or TenantBoundVersion))
        {
            throw new CryptographicException("Unsupported managed key envelope.");
        }

        var version = envelope[0];
        if (version == TenantBoundVersion && context.TenantId is null)
        {
            throw new CryptographicException("A tenant context is required for this managed key envelope.");
        }

        var wrappedLength = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(1));
        if (wrappedLength is < 1 or > MaxWrappedKeyLength ||
            envelope.Length < PrefixLength + wrappedLength + NonceLength + TagLength)
        {
            throw new CryptographicException("Malformed managed key envelope.");
        }

        var decryptContext = version == LegacyVersion && context.TenantId is not null
            ? context with { TenantId = null }
            : context;
        return new EnvelopeHeader(wrappedLength, decryptContext);
    }

    public async Task<byte[]> DecryptAsync(
        byte[] envelope, ManagedKeyContext context, CancellationToken cancellationToken = default)
    {
        var header = ParseHeader(envelope, context);
        var key = await wrappingKey.UnwrapAsync(envelope.AsSpan(PrefixLength, header.WrappedLength).ToArray(),
            header.Context, cancellationToken).ConfigureAwait(false);
        try
        {
            if (key.Length != KeyLength)
            {
                throw new CryptographicException("The managed wrapping key returned an invalid data key.");
            }

            var nonceOffset = PrefixLength + header.WrappedLength;
            var tagOffset = nonceOffset + NonceLength;
            var ciphertextOffset = tagOffset + TagLength;
            var result = new byte[envelope.Length - ciphertextOffset];
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(envelope.AsSpan(nonceOffset, NonceLength), envelope.AsSpan(ciphertextOffset),
                envelope.AsSpan(tagOffset, TagLength), result, header.Context.GetAssociatedData());
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task VerifyAsync(ManagedKeyContext context, CancellationToken cancellationToken)
    {
        var challenge = RandomNumberGenerator.GetBytes(KeyLength);
        try
        {
            var ciphertext = await EncryptAsync(challenge, context, cancellationToken).ConfigureAwait(false);
            var plaintext = await DecryptAsync(ciphertext, context, cancellationToken).ConfigureAwait(false);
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
}

// This process-local key is used only by development and in-process test hosts.
internal sealed class EphemeralWrappingKey : IManagedWrappingKey
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        return Task.FromResult(aes.EncryptKeyWrapPadded(plaintext));
    }

    public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        return Task.FromResult(aes.DecryptKeyWrapPadded(ciphertext));
    }

}
