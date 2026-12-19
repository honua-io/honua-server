// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Xunit;

namespace Honua.Server.Tests.OperationsHardening;

[Trait("Tier", "Fast")]
public sealed class OperationIdempotencyRegressionTests
{
    [Fact]
    public async Task AcceptAsync_UnboundRetryOnCancelledEnvelope_UsesCompareAndSetWithoutClobberingCompleted()
    {
        var store = new RacingOperationInstanceStore();
        var audit = new StubAuditLog();
        var factory = new OperationEnvelopeFactory(store, audit, TimeProvider.System);
        var context = new OperationPolicyContext
        {
            PrincipalId = "user-1",
            TenantId = "tenant-a",
            IdempotencyKey = "idem-1",
        };

        var result = await factory.CreateAcceptedAsync(
            "admin.test",
            context,
            CancellationToken.None);

        Assert.Equal(0, store.UnconditionalSetCalls);
        Assert.Equal(1, store.TrySetCalls);
        Assert.Equal(OperationHandleStatus.Completed, result.Status);
    }

    private sealed class StubAuditLog : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("audit-retry-1");
    }

    private sealed class RacingOperationInstanceStore : IOperationInstanceStore
    {
        private OperationHandle _current = new()
        {
            OperationInstanceId = "opinst-race-test",
            OperationId = "admin.test",
            CorrelationId = "corr-1",
            AuditId = "audit-1",
            TenantId = "tenant-a",
            Status = OperationHandleStatus.Cancelled,
            Version = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        public int UnconditionalSetCalls { get; private set; }
        public int TrySetCalls { get; private set; }

        public Task<bool> TryCreateAsync(OperationHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<OperationHandle?> GetAsync(string operationInstanceId, CancellationToken cancellationToken = default)
            => Task.FromResult<OperationHandle?>(_current);

        public Task SetAsync(OperationHandle handle, CancellationToken cancellationToken = default)
        {
            UnconditionalSetCalls++;
            _current = handle with { Version = _current.Version + 1 };
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(OperationHandle handle, long expectedVersion, CancellationToken cancellationToken = default)
        {
            TrySetCalls++;
            // Simulate another retry winning the race and completing the operation before our CAS write.
            _current = _current with
            {
                Status = OperationHandleStatus.Completed,
                Version = expectedVersion + 1,
            };
            return Task.FromResult(false);
        }

        public Task<IReadOnlyList<OperationHandle>> ListActiveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OperationHandle>>([_current]);

        public Task<bool> TryAcquireLeaseAsync(string leaseId, string ownerId, TimeSpan duration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string leaseId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
