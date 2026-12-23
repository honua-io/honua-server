// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    [UnitTest]
    public async Task SubmitAsync_ValueOutsideTheTargetLayersDomain_IsRejectedWithoutAWrite()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter();
        var nameDomain = new MetadataV2FieldDomain
        {
            Type = "codedValue",
            CodedValues =
            [
                new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("A"), Name = "A" },
                new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("B"), Name = "B" },
            ],
        };
        var service = CreateService(store, writer, new() { NameDomain = nameDomain });
        var context = CreateContext(CreateSubmission("off-domain-1"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFieldRuleViolated")
            .Which.Message.Should().Contain("'name'");
        writer.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    public Task SubmitAsync_RejectedSubmissionReplay_WhenCreateAllowed_KeepsBadRequest()
        => AssertRejectedReplayStatusAsync(new FakeFormPackageStore(), StatusCodes.Status400BadRequest);

    [UnitTest]
    public Task SubmitAsync_RejectedSubmissionReplay_WhenCreateForbidden_KeepsForbidden()
        => AssertRejectedReplayStatusAsync(
            new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]),
            StatusCodes.Status403Forbidden);

    private async Task AssertRejectedReplayStatusAsync(FakeFormPackageStore store, int expectedStatus)
    {
        using var requestServices = CreateRequestServices();
        var writer = new FakeFeatureWriter();
        var nameDomain = new MetadataV2FieldDomain
        {
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("A"), Name = "A" }],
        };
        var service = CreateService(store, writer, new() { NameDomain = nameDomain });
        var submission = CreateSubmission("rejected-replay");

        var first = CreateContext(submission, requestServices);
        await (await service.SubmitAsync(first, store.PackageVersion.FormId)).ExecuteAsync(first);
        var replay = CreateContext(submission, requestServices);
        await (await service.SubmitAsync(replay, store.PackageVersion.FormId)).ExecuteAsync(replay);

        first.Response.StatusCode.Should().Be(expectedStatus);
        replay.Response.StatusCode.Should().Be(expectedStatus);
        var body = ReadResponseBody(replay);
        body.Status.Should().Be("rejected");
        body.IdempotentReplay.Should().BeTrue();
        writer.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WhenAPhotoIsNotStored_ReportsItAndTellsTheClientHowToRecover()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(includeAttachment: true);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore
        {
            OnUpload = () => throw new IOException("Object store unavailable.")
        };
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var submission = CreateSubmission("photo-fails-1", includeAttachment: true);

        var first = CreateMultipartContext(submission, requestServices, CreateFormFile());
        await (await service.SubmitAsync(first, store.PackageVersion.FormId)).ExecuteAsync(first);
        var replay = CreateMultipartContext(submission, requestServices, CreateFormFile());
        await (await service.SubmitAsync(replay, store.PackageVersion.FormId)).ExecuteAsync(replay);

        var body = ReadResponseBody(first);
        body.Status.Should().Be("acceptedWithAttachmentFailures");
        body.EditOutcome!.Succeeded.Should().BeTrue();
        body.AttachmentOutcomes.Should().ContainSingle().Which.Status.Should().Be("failed");
        body.Retry.Should().NotBeNull();
        body.Retry!.Reason.Should().Contain("addAttachment").And.Contain($"feature {body.TargetFeatureId}");
        var replayed = ReadResponseBody(replay);
        replayed.IdempotentReplay.Should().BeTrue();
        replayed.Status.Should().Be("acceptedWithAttachmentFailures");
        writer.ApplyEditsCalls.Should().Be(1);
    }
}
