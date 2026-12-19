// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningAuditIntegrationTests
{
    private sealed class InterceptingConnectionProvider(
        IAdoNetDatabaseConnectionProvider inner,
        Func<Task> onOpen) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => inner.GetConnectionString();
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            await onOpen().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await inner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => inner.OpenTransactionAsync(isolationLevel, cancellationToken);
    }

    private sealed class SimulatedLostLock : IVersionLock
    {
        private readonly CancellationTokenSource _lost = new();
        public Task LoseLockAsync() => _lost.CancelAsync();

        public Task<IVersionLockHandle?> TryAcquireAsync(
            string service, Guid versionId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult<IVersionLockHandle?>(new Handle(_lost.Token));

        private sealed class Handle(CancellationToken token) : IVersionLockHandle
        {
            public CancellationToken LockLostToken => token;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
