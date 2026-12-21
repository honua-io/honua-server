// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Events;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    [UnitTheory]
    [InlineData(FormSubmissionOperations.Create)]
    [InlineData(FormSubmissionOperations.Update)]
    [InlineData(FormSubmissionOperations.Delete)]
    public async Task SubmitAsync_CommittedEditWithoutAnOutbox_PublishesOneChangeEvent(string operation)
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [operation]);
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var service = CreateService(store, new FakeFeatureWriter(), new() { EventPublisher = publisher });
        var targetFeatureId = operation == FormSubmissionOperations.Create ? (long?)null : 101;
        var submission = CreateSubmission($"event-{operation}", operation, targetFeatureId: targetFeatureId);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));
        await SubmitAsync(service, store, CreateContext(submission, requestServices));

        await publisher.Received(1).PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(change =>
                change.Operation == operation &&
                change.ObjectId == 101 &&
                change.ServiceId == TargetServiceName &&
                change.RequestId == response.SubmissionId.ToString("D")),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_FailedEdit_PublishesNoChangeEvent()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter
        {
            Result = FeatureEditResult.Rollback(updateResults: ImmutableArray.Create(EditOperationResult.Failure("conflict", objectId: 101)))
        };
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var service = CreateService(store, writer, new() { EventPublisher = publisher });
        var submission = CreateSubmission("event-failed", FormSubmissionOperations.Update, targetFeatureId: 101);

        var response = await SubmitAsync(service, store, CreateContext(submission, requestServices));

        response.Status.Should().Be("failed");
        await publisher.DidNotReceive().PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_WhenTheSavedRowCannotBeReadBack_StaysAcceptedAndStoresAttachments()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(includeAttachment: true);
        var attachments = new RecordingAttachmentStore();
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("Read failed."));
        var service = CreateService(store, new FakeFeatureWriter(), new() { AttachmentStore = attachments, FeatureReader = reader });
        var submission = CreateSubmission("read-back-fails", includeAttachment: true);

        var response = await SubmitAsync(service, store, CreateMultipartContext(submission, requestServices, CreateFormFile()));

        response.Status.Should().Be("accepted");
        attachments.UploadCalls.Should().Be(1);
    }

    private static async Task<FormSubmissionResponse> SubmitAsync(
        FormSubmissionService service,
        FakeFormPackageStore store,
        DefaultHttpContext context)
    {
        await (await service.SubmitAsync(context, store.PackageVersion.FormId)).ExecuteAsync(context);
        return ReadResponseBody(context);
    }
}
