// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Postgres.UnitTests.Features.FeatureStore;

public sealed class AgentFeatureWriteGuardTests
{
    private readonly IFeatureQueryBuilder _queryBuilder = Substitute.For<IFeatureQueryBuilder>();
    private readonly IFeatureDataAccess _dataAccess = Substitute.For<IFeatureDataAccess>();
    private readonly IFeatureCacheManager _cacheManager = Substitute.For<IFeatureCacheManager>();
    private readonly PostgresFeatureStoreRefactored _store;

    public AgentFeatureWriteGuardTests()
    {
        _store = new PostgresFeatureStoreRefactored(_queryBuilder, _dataAccess, _cacheManager);
    }

    [UnitTest]
    public async Task WriteOperations_WhenAgentWriteGuardIsBlocked_ThrowResourceAccessDeniedWithoutTouchingDataAccess()
    {
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty);
        var batch = new FeatureEditBatch { Creates = [feature] };
        var receipt = new FeatureEditIdempotencyReceipt
        {
            Scope = "edit-1",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Payload = static _ => ReadOnlyMemory<byte>.Empty,
        };

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await ((Func<Task>)(() => _store.CreateAsync(1, feature)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => _store.UpdateAsync(1, feature)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => _store.DeleteAsync(1, 1)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => _store.ApplyEditsAsync(1, batch)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => _store.ApplyEditsAsync(1, batch, receipt)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => _store.BeginTransactionAsync()))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();

        _dataAccess.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task WriteOperations_WhenAgentWriteGuardAllows_DelegateToDataAccess()
    {
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty);
        _dataAccess.CreateFeatureAsync(1, feature, Arg.Any<CancellationToken>()).Returns(feature);

        using var _ = AgentFeatureWriteGuard.BeginAllowed();
        var created = await _store.CreateAsync(1, feature);

        created.Should().Be(feature);
        await _dataAccess.Received(1).CreateFeatureAsync(1, feature, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void AgentFeatureWriteApprovalRequiredException_DerivesFromResourceAccessDeniedException()
    {
        var exception = new AgentFeatureWriteApprovalRequiredException();

        exception.Should().BeAssignableTo<ResourceAccessDeniedException>();
        exception.Message.Should().Contain("human approval");
    }

    [UnitTest]
    public async Task PostgresAttachmentStore_WhenAgentWriteGuardIsBlocked_ThrowsWithoutOpeningConnections()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var fileStorage = Substitute.For<ICloudFileStorage>();
        var attachmentStore = new PostgresAttachmentStore(
            connectionProvider,
            fileStorage,
            NullLogger<PostgresAttachmentStore>.Instance,
            schemaName: "honua");
        var attachment = Attachment.Create(1, 10, 1, "photo.png", "image/png", 4, DateTime.UtcNow, "blob-1");

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await ((Func<Task>)(() => attachmentStore.CreateAsync(1, 10, attachment)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => attachmentStore.UpdateAsync(1, 10, attachment)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => attachmentStore.UpdateKeywordsAsync(1, 10, 1, "tag")))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => attachmentStore.ReplaceAsync(1, 10, 1, "photo.png", "image/png", new MemoryStream([1, 2, 3, 4]))))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => attachmentStore.DeleteAsync(1, 10, 1)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => attachmentStore.UploadAsync(1, 10, "photo.png", "image/png", new MemoryStream([1, 2, 3, 4]))))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();

        connectionProvider.ReceivedCalls().Should().BeEmpty();
        fileStorage.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task AttachmentUploadAndMutationStores_WhenAgentWriteGuardIsBlocked_ThrowWithoutOpeningConnections()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var attachmentStore = new PostgresAttachmentStore(
            connectionProvider,
            Substitute.For<ICloudFileStorage>(),
            NullLogger<PostgresAttachmentStore>.Instance,
            schemaName: "honua");
        var mutationStore = new PostgresAttachmentMutationStore(connectionProvider, "honua", attachmentStore);
        var sessionStore = new PostgresAttachmentUploadSessionStore(connectionProvider, "honua", attachmentStore);
        var sessionKey = new AttachmentUploadSessionKey("owner", Guid.NewGuid());

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await ((Func<Task>)(() => mutationStore.DeleteAsync(CreateDeleteRequest())))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => sessionStore.BeginAsync(CreateUploadRequest())))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => sessionStore.AppendAsync(new AttachmentUploadChunk
        {
            Key = sessionKey,
            OffsetBytes = 0,
            Content = [1, 2],
            Sha256 = new byte[32],
        }))).Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => sessionStore.CommitAsync(sessionKey, "blob-1")))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => sessionStore.AbortAsync(sessionKey)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();

        connectionProvider.ReceivedCalls().Should().BeEmpty();
    }

    private static AttachmentDeleteRequest CreateDeleteRequest() => new()
    {
        OwnerId = "owner",
        ServiceId = "svc",
        LayerId = 1,
        FeatureId = 10,
        AttachmentId = 1,
        IdempotencyKey = "idem-1",
        Lifetime = TimeSpan.FromHours(1),
    };

    private static AttachmentUploadRequest CreateUploadRequest() => new()
    {
        OwnerId = "owner",
        ServiceId = "svc",
        LayerId = 1,
        FeatureId = 10,
        Operation = "unary",
        IdempotencyKey = "idem-2",
        Filename = "photo.png",
        ContentType = "image/png",
        ExpectedSize = 4,
        Sha256 = new byte[32],
        MaxChunkBytes = 1024,
        Lifetime = TimeSpan.FromHours(1),
    };

    [UnitTest]
    public async Task VersionManagerReconcileAndPost_WhenAgentWriteGuardIsBlocked_ThrowWithoutAcquiringVersionLock()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var versionLock = Substitute.For<IVersionLock>();
        var manager = new PostgresVersionManager(connectionProvider, schemaName: "public", versionLock: versionLock);
        var versionId = Guid.NewGuid();

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await ((Func<Task>)(() => manager.ReconcileAsync(versionId)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => manager.ResolveConflictsAsync(versionId, [])))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();
        await ((Func<Task>)(() => manager.PostAsync(versionId)))
            .Should().ThrowAsync<AgentFeatureWriteApprovalRequiredException>();

        versionLock.ReceivedCalls().Should().BeEmpty();
        connectionProvider.ReceivedCalls().Should().BeEmpty();
    }
}
