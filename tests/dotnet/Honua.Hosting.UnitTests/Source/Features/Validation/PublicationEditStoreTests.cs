// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Features.Validation;

[Protocol(TestProtocols.Infrastructure)]
public sealed class PublicationEditStoreTests
{
    [UnitTest]
    [Operation(Operations.Update)]
    public async Task ResolveSourceAsync_WithAuditAndLockDecorators_WrapsExternalWriterInLockThenAuditOrder()
    {
        var connectionId = Guid.NewGuid();
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(connectionId);
        var boundWriter = new StubOutboxFeatureWriter
        {
            FixedResult = FeatureEditResult.Success(0, 0, 1, [], deleteResults: [EditOperationResult.Success(10)])
        };
        var auditLog = Substitute.For<IAuditLog>();
        var router = BoundSqlServerEditFixture.CreateRouter(connectionId, Substitute.For<IFeatureReader>(), boundWriter);
        await using var serviceProvider = BuildServiceProvider(bundle.Snapshot, router, auditLog);
        var httpContext = CreateHttpContext(serviceProvider, "editor-b");

        var store = await new PublicationEditTarget(bundle.Snapshot, bundle.Service, bundle.Publication)
            .ResolveSourceAsync(httpContext, CancellationToken.None);

        store.Should().NotBeNull();
        store!.Writer.Should().BeOfType<FeatureLockEnforcingFeatureWriter>();

        await AssertLockedDeleteIsBlockedBeforeAuditAsync(serviceProvider, store.Writer, boundWriter);
        await auditLog.DidNotReceive().RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>());
        await AssertUnleasedDeleteReachesBoundWriterAndAuditsAsync(store.Writer, boundWriter, auditLog);
    }

    private static async Task AssertLockedDeleteIsBlockedBeforeAuditAsync(
        IServiceProvider services, IFeatureWriter writer, StubOutboxFeatureWriter inner)
    {
        var locks = services.GetRequiredService<IFeatureLockService>();
        await locks.ClaimAsync(
            FeatureRef.Canonical("svc", 7, 42),
            new LockHolder("editor-a", "Editor A"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None);

        var blocked = await writer.ApplyEditsAsync(7, FeatureEditBatch.Create(deletes: [42]), CancellationToken.None);

        blocked.WasRolledBack.Should().BeTrue();
        blocked.DeleteResults.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(FeatureLockEnforcingFeatureWriter.LockedErrorCode);
        inner.ApplyCalls.Should().Be(0);
    }

    private static async Task AssertUnleasedDeleteReachesBoundWriterAndAuditsAsync(
        IFeatureWriter writer, StubOutboxFeatureWriter inner, IAuditLog auditLog)
    {
        var applied = await writer.ApplyEditsAsync(7, FeatureEditBatch.Create(deletes: [10]), CancellationToken.None);

        applied.IsSuccess.Should().BeTrue();
        inner.ApplyCalls.Should().Be(1);
        await auditLog.Received(1).RecordAsync(
            Arg.Is<AuditEvent>(evt => evt.Outcome == AuditOutcome.Success),
            Arg.Any<CancellationToken>());
    }

    private static ServiceProvider BuildServiceProvider(
        Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphSnapshot snapshot,
        Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter router,
        IAuditLog auditLog)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var services = new ServiceCollection();
        services.AddSingleton(snapshotProvider);
        services.AddSingleton(router);
        services.AddSingleton(auditLog);
        services.AddSingleton(Substitute.For<IFeatureWriter>());
        services.AddAuditingFeatureWriter();
        services.AddFeatureLockEnforcingFeatureWriter();
        services.AddSourceBackedWriteGuard();
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider serviceProvider, string userId)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"))
        };
        serviceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        return context;
    }
}
