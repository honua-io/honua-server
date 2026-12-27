// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;

namespace Honua.Server.Features.Operations;

internal readonly record struct SavedConnectionCiphertext(Guid ConnectionId, byte[] Value, int Version)
{
    public string? TenantId { get; init; }
}

internal sealed class ManagedConnectionEncryptionService(IManagedWrappingKey wrappingKey)
    : IConnectionEncryptionService, IBoundReadConnectionDecryptor, IDisposable
{
    internal const string Purpose = "Honua.Server.SavedConnection.v1";
    private const int EnvelopeVersion = 2;
    private readonly ManagedKeyEnvelope _envelope = new(wrappingKey);

    private readonly Lock _boundReadLock = new();
    private readonly Dictionary<BoundReadKey, TaskCompletionSource<string>?> _pendingBoundReads = new();
    private readonly record struct BoundReadKey
    {
        public string? TenantId { get; init; }
        public string Id { get; init; }
        public Guid ConnectionId { get; init; }
        public DateTime UpdatedAt { get; init; }
        public int Version { get; init; }
        public string CiphertextDigest { get; init; }
    }

    public Task<string> DecryptForBoundReadAsync(DataConnection connection)
    {
        // The registry material is mutable. Use the same snapshot for hashing and decryption.
        var ciphertext = connection.EncryptedConnectionString.AsSpan().ToArray();
        var key = new BoundReadKey
        {
            TenantId = connection.TenantId,
            Id = connection.Id,
            ConnectionId = connection.ConnectionId,
            UpdatedAt = connection.UpdatedAt,
            Version = connection.EncryptionKeyVersion,
            CiphertextDigest = Convert.ToHexString(SHA256.HashData(ciphertext))
        };
        TaskCompletionSource<string> batch;
        lock (_boundReadLock)
        {
            if (_pendingBoundReads.TryGetValue(key, out var pending))
            {
                // Never join a dispatched unwrap: its key authorization could predate this read.
                // Only reads waiting for the NEXT authorization decision share its result.
                if (pending is null)
                {
                    pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingBoundReads[key] = pending;
                }

                return pending.Task;
            }

            _pendingBoundReads.Add(key, null);
            batch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _ = DecryptBoundReadBatchesAsync(key, ciphertext, batch);
        return batch.Task;
    }

    private async Task DecryptBoundReadBatchesAsync(
        BoundReadKey key, byte[] ciphertext, TaskCompletionSource<string> batch)
    {
        while (true)
        {
            try
            {
                batch.SetResult(await DecryptConnectionStringAsync(
                        new SavedConnectionCiphertext(key.ConnectionId, ciphertext, key.Version) { TenantId = key.TenantId })
                    .ConfigureAwait(false));
            }
            catch (OperationCanceledException ex)
            {
                batch.SetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                batch.SetException(ex);
            }

            lock (_boundReadLock)
            {
                if (_pendingBoundReads[key] is not { } next)
                {
                    _pendingBoundReads.Remove(key);
                    return;
                }

                _pendingBoundReads[key] = null;
                batch = next;
            }
        }
    }

    public Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString)
        => EncryptConnectionStringCoreAsync(connectionId, connectionString, tenantId: null);

    public Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString, string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return EncryptConnectionStringCoreAsync(connectionId, connectionString, tenantId);
    }

    private async Task<byte[]> EncryptConnectionStringCoreAsync(
        Guid connectionId, string connectionString, string? tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var binding = GetContext(connectionId, tenantId);
        var plaintext = Encoding.UTF8.GetBytes(connectionString);
        try
        {
            return await _envelope.EncryptAsync(plaintext, binding).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion)
        => DecryptConnectionStringAsync(new SavedConnectionCiphertext(connectionId, encryptedData, keyVersion));

    public async Task<string> DecryptConnectionStringAsync(SavedConnectionCiphertext encrypted)
    {
        var plaintext = await DecryptAsync(encrypted, CancellationToken.None).ConfigureAwait(false);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task ValidatePersistedAsync(SavedConnectionCiphertext encrypted, CancellationToken token)
    {
        var plaintext = await DecryptAsync(encrypted, token).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(plaintext);
    }

    private Task<byte[]> DecryptAsync(SavedConnectionCiphertext encrypted, CancellationToken token)
    {
        if (encrypted.Version != EnvelopeVersion)
        {
            throw new CryptographicException("The saved connection uses an unsupported encryption envelope.");
        }

        var tenantId = string.IsNullOrWhiteSpace(encrypted.TenantId) ? null : encrypted.TenantId;
        return _envelope.DecryptAsync(encrypted.Value, GetContext(encrypted.ConnectionId, tenantId), token);
    }

    public Task VerifyKeyAsync(CancellationToken token)
        => _envelope.VerifyAsync(GetContext(Guid.NewGuid()), token);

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

    private static ManagedKeyContext GetContext(Guid connectionId, string? tenantId = null)
        => connectionId != Guid.Empty
            ? new ManagedKeyContext(Purpose, connectionId.ToString("D"), tenantId)
            : throw new CryptographicException("A saved connection identifier is required.");

    public void Dispose() => (wrappingKey as IDisposable)?.Dispose();
}
