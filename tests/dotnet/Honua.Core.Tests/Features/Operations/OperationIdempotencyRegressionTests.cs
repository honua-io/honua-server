// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.OperationsHardening;

[Trait("Tier", "Fast")]
public sealed class OperationIdempotencyRegressionTests
{
    [Fact]
    public async Task AcceptAsync_UnboundRetryOnCancelledEnvelope_UsesCompareAndSetWithoutClobberingCompleted()
    {
        var current = CreateCancelledHandle();
        var store = Substitute.For<IOperationInstanceStore>();
        store.TryCreateAsync(Arg.Any<OperationHandle>(), Arg.Any<CancellationToken>()).Returns(false);
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => current);
        store.TrySetAsync(Arg.Any<OperationHandle>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                current = current with { Status = OperationHandleStatus.Completed, Version = call.ArgAt<long>(1) + 1 };
                return false;
            });
        var audit = Substitute.For<IAuditLog>();
        audit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns("audit-retry-1");
        var factory = new OperationEnvelopeFactory(store, audit, TimeProvider.System);
        var context = new OperationPolicyContext { PrincipalId = "user-1", TenantId = "tenant-a", IdempotencyKey = "idem-1" };

        var result = await factory.CreateAcceptedAsync("admin.test", context, CancellationToken.None);

        await store.DidNotReceive().SetAsync(Arg.Any<OperationHandle>(), Arg.Any<CancellationToken>());
        await store.Received(1).TrySetAsync(Arg.Any<OperationHandle>(), 3, Arg.Any<CancellationToken>());
        Assert.Equal(OperationHandleStatus.Completed, result.Status);
    }

    private static OperationHandle CreateCancelledHandle() => new()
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
}
