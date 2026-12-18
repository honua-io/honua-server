// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.OperationLineage;

public sealed class AgentFeatureWriteBypassRegressionTests
{
    [UnitTest]
    [SecurityTest]
    public async Task RestAttachmentHandler_WhenAgentWriteGuardIsBlocked_Returns403WithoutTouchingStore()
    {
        var store = Substitute.For<IAttachmentStore>();
        var context = new DefaultHttpContext();
        var fileBytes = Encoding.UTF8.GetBytes("hello");
        using var stream = new MemoryStream(fileBytes);
        var formFile = new FormFile(stream, 0, fileBytes.Length, "attachment", "note.txt")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain",
        };
        var limits = new AttachmentLimits();
        var security = new FileUploadSecurityOptions();
        var logger = NullLogger<AttachmentOperations>.Instance;

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        var addResult = await AttachmentHandler.AddAttachmentAsync(
            context, 1, 10, formFile, null, store, limits, security, logger, CancellationToken.None);
        var updateResult = await AttachmentHandler.UpdateAttachmentAsync(
            context, 1, 10, 5, formFile, null, store, limits, security, logger, CancellationToken.None);
        var deleteResult = await AttachmentHandler.DeleteAttachmentsAsync(
            context, 1, 10, [5, 6], store, logger, CancellationToken.None);

        addResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        updateResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        deleteResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        store.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [SecurityTest]
    public async Task GrpcAttachmentMutations_WhenAgentWriteGuardIsBlocked_ThrowPermissionDeniedWithoutTouchingDependencies()
    {
        var validator = Substitute.For<IResourceValidator>();
        using var receipts = new GrpcApplyEditsReceipts();
        var service = new HonuaFeatureService(
            validator,
            Substitute.For<IFeatureReader>(),
            Substitute.For<IFeatureWriter>(),
            Substitute.For<IStreamingFeatureStore>(),
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(Substitute.For<ICrsDetectionService>(), Substitute.For<ICrsRegistry>()),
            new FeatureMutationEventService(
                Substitute.For<IFeatureChangeEventPublisher>(),
                outboxCapabilityProvider: Substitute.For<IOutboxCapabilityProvider>()),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            receipts);
        var callContext = Substitute.For<ServerCallContext>();

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await ((Func<Task>)(() => service.BeginAttachmentUpload(new Proto.BeginAttachmentUploadRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);
        await ((Func<Task>)(() => service.UploadAttachment(new Proto.UploadAttachmentRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);
        await ((Func<Task>)(() => service.UploadAttachmentChunk(new Proto.UploadAttachmentChunkRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);
        await ((Func<Task>)(() => service.CommitAttachmentUpload(new Proto.CommitAttachmentUploadRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);
        await ((Func<Task>)(() => service.AbortAttachmentUpload(new Proto.AbortAttachmentUploadRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);
        await ((Func<Task>)(() => service.DeleteAttachment(new Proto.DeleteAttachmentRequest(), callContext)))
            .Should().ThrowAsync<RpcException>().Where(ex => ex.StatusCode == StatusCode.PermissionDenied);

        validator.ReceivedCalls().Should().BeEmpty();
    }
}
