// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Security.Abstractions;

namespace Honua.Server.Features.Operations;

internal sealed class ManagedConnectionEncryptionService(IManagedWrappingKey wrappingKey)
    : IConnectionEncryptionService, IDisposable
{
    internal const string Purpose = "Honua.Server.SavedConnection.v1";
    private const int EnvelopeVersion = 2;
    private readonly ManagedKeyEnvelope _envelope = new(wrappingKey);

    public async Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var binding = GetBinding(connectionId);
        var plaintext = Encoding.UTF8.GetBytes(connectionString);
        try
        {
            return await _envelope.EncryptAsync(plaintext, Purpose, binding).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion)
    {
        var plaintext = await DecryptAsync(connectionId, encryptedData, keyVersion, CancellationToken.None)
            .ConfigureAwait(false);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task ValidatePersistedAsync(Guid connectionId, byte[] encryptedData, int keyVersion, CancellationToken token)
    {
        var plaintext = await DecryptAsync(connectionId, encryptedData, keyVersion, token).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(plaintext);
    }

    private Task<byte[]> DecryptAsync(Guid connectionId, byte[] encryptedData, int keyVersion, CancellationToken token)
    {
        if (keyVersion != EnvelopeVersion)
        {
            throw new CryptographicException("The saved connection uses an unsupported encryption envelope.");
        }

        return _envelope.DecryptAsync(encryptedData, Purpose, GetBinding(connectionId), token);
    }

    public Task VerifyKeyAsync(CancellationToken token)
        => _envelope.VerifyAsync(Purpose, Guid.NewGuid().ToString("D"), token);

    public Task<int> GetCurrentKeyVersionAsync() => Task.FromResult(EnvelopeVersion);

    public async Task<bool> ValidateEncryptionAsync()
    {
        try
        {
            await VerifyKeyAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public Task<int> RotateKeyAsync()
        => throw new NotSupportedException("Manage wrapping key rotation in AWS KMS or Vault Transit.");

    private static string GetBinding(Guid connectionId)
        => connectionId != Guid.Empty
            ? connectionId.ToString("D")
            : throw new CryptographicException("A saved connection identifier is required.");

    public void Dispose() => (wrappingKey as IDisposable)?.Dispose();
}
