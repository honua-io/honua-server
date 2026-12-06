// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Threading.Channels;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ManagedBoundReadDecryptionTests
{
    [UnitTest]
    public async Task DecryptForBoundReadAsync_WaitingReadsShareTheNextDecisionAndObserveRevocation()
    {
        var key = new ControlledWrappingKey();
        using var service = new ManagedConnectionEncryptionService(key);
        var connection = await CreateConnectionAsync(service);

        var first = service.DecryptForBoundReadAsync(connection);
        var firstDecision = await key.NextDecisionAsync();
        var queued = Enumerable.Range(0, 8)
            .Select(_ => service.DecryptForBoundReadAsync(Snapshot(connection))).ToArray();
        firstDecision.SetResult(true);
        (await first).Should().Be("source");
        var nextDecision = await key.NextDecisionAsync();
        nextDecision.SetResult(false);
        foreach (var task in queued)
        {
            Func<Task> read = () => task;
            await read.Should().ThrowAsync<CryptographicException>();
        }

        var retry = service.DecryptForBoundReadAsync(connection);
        var retryDecision = await key.NextDecisionAsync();
        var remaining = Enumerable.Range(0, 8)
            .Select(_ => service.DecryptForBoundReadAsync(Snapshot(connection))).ToArray();
        retryDecision.SetResult(true);
        (await retry).Should().Be("source");
        (await key.NextDecisionAsync()).SetResult(true);
        (await Task.WhenAll(remaining)).Should().OnlyContain(value => value == "source");
        var independentRead = service.DecryptForBoundReadAsync(connection);
        (await key.NextDecisionAsync()).SetResult(false);
        Func<Task> afterRevocation = () => independentRead;
        await afterRevocation.Should().ThrowAsync<CryptographicException>();
        key.Unwraps.Should().Be(5);
    }

    [UnitTest]
    public async Task DecryptForBoundReadAsync_RotatedOrDistinctBindingsUseIndependentDecisions()
    {
        var key = new ControlledWrappingKey();
        using var service = new ManagedConnectionEncryptionService(key);
        var connection = await CreateConnectionAsync(service);
        var first = service.DecryptForBoundReadAsync(connection);
        var firstDecision = await key.NextDecisionAsync();

        // ReadDataConnection materializes independent snapshots on each request.
        var otherTenant = Snapshot(connection);
        otherTenant.TenantId = "tenant-b";
        var updated = Snapshot(connection);
        updated.UpdatedAt = updated.UpdatedAt.AddSeconds(1);
        var rotated = Snapshot(connection);
        rotated.EncryptedConnectionString = await service.EncryptConnectionStringAsync(connection.ConnectionId, "rotated");
        var foreignId = Snapshot(connection);
        foreignId.ConnectionId = Guid.NewGuid();
        var badVersion = Snapshot(connection);
        badVersion.EncryptionKeyVersion++;

        var tenantRead = service.DecryptForBoundReadAsync(otherTenant);
        var updatedRead = service.DecryptForBoundReadAsync(updated);
        var rotatedRead = service.DecryptForBoundReadAsync(rotated);
        var foreignRead = service.DecryptForBoundReadAsync(foreignId);
        Func<Task> invalidEnvelope = () => service.DecryptForBoundReadAsync(badVersion);
        await invalidEnvelope.Should().ThrowAsync<CryptographicException>();

        for (var i = 0; i < 4; i++)
        {
            (await key.NextDecisionAsync()).SetResult(true);
        }
        (await tenantRead).Should().Be("source");
        (await updatedRead).Should().Be("source");
        (await rotatedRead).Should().Be("rotated");
        Func<Task> foreignContext = () => foreignRead;
        await foreignContext.Should().ThrowAsync<CryptographicException>();
        firstDecision.SetResult(true);
        (await first).Should().Be("source");
    }

    private static async Task<DataConnection> CreateConnectionAsync(ManagedConnectionEncryptionService service)
    {
        var connection = new DataConnection { Id = "source", TenantId = "tenant-a" };
        connection.EncryptionKeyVersion = await service.GetCurrentKeyVersionAsync();
        connection.EncryptedConnectionString = await service.EncryptConnectionStringAsync(connection.ConnectionId, "source");
        return connection;
    }

    private static DataConnection Snapshot(DataConnection source) => new()
    {
        Id = source.Id,
        TenantId = source.TenantId,
        UpdatedAt = source.UpdatedAt,
        ConnectionId = source.ConnectionId,
        EncryptedConnectionString = source.EncryptedConnectionString.AsSpan().ToArray(),
        EncryptionKeyVersion = source.EncryptionKeyVersion,
    };

    private sealed class ControlledWrappingKey : IManagedWrappingKey
    {
        private readonly EphemeralWrappingKey _key = new();
        private readonly Channel<TaskCompletionSource<bool>> _decisions = Channel.CreateUnbounded<TaskCompletionSource<bool>>();
        private int _unwraps;
        public int Unwraps => Volatile.Read(ref _unwraps);

        public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
            => _key.WrapAsync(plaintext, context, cancellationToken);

        public async Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _unwraps);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _decisions.Writer.WriteAsync(decision, cancellationToken);
            if (!await decision.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken))
            {
                throw new CryptographicException("The test key is disabled.");
            }
            return await _key.UnwrapAsync(ciphertext, context, cancellationToken);
        }

        public Task<TaskCompletionSource<bool>> NextDecisionAsync()
            => _decisions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
