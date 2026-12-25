// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Server.Features.Forms;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    private static readonly MetadataV2OwnerEditPolicy EnabledOwnerPolicy = new()
    {
        Enabled = true,
        OwnerField = "owner",
        StampOwnerOnInsert = true
    };

    [UnitTheory]
    [InlineData(FormSubmissionOperations.Update)]
    [InlineData(FormSubmissionOperations.Delete)]
    public async Task SubmitAsync_NonOwnerMutation_IsRejectedBeforeWriter(string operation)
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [operation]);
        var writer = new FakeFeatureWriter();
        var reader = ReaderWithOwner("another-user");
        var service = CreateService(store, writer, new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy });
        var context = CreateContext(CreateSubmission($"other-{operation}", operation, targetFeatureId: 101), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().ContainSingle(issue => issue.Code == "ownerEditDenied");
        body.ValidationIssues[0].Message.Should().NotContain("another-user");
        writer.ApplyEditsCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(1);
        await reader.Received(1).QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_OwnerDenialReplay_RemainsForbiddenWithoutASecondWriteOrClaim()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var writer = new FakeFeatureWriter();
        var reader = ReaderWithOwner("another-user");
        var service = CreateService(store, writer, new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy });
        var request = CreateSubmission("owner-denial-replay", FormSubmissionOperations.Update, targetFeatureId: 101);
        var firstContext = CreateContext(request, requestServices);

        var first = await service.SubmitAsync(firstContext, store.PackageVersion.FormId);
        await first.ExecuteAsync(firstContext);
        firstContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var replayContext = CreateContext(request, requestServices);
        var replay = await service.SubmitAsync(replayContext, store.PackageVersion.FormId);
        await replay.ExecuteAsync(replayContext);

        replayContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var replayBody = ReadResponseBody(replayContext);
        replayBody.IdempotentReplay.Should().BeTrue();
        replayBody.ValidationIssues.Should().ContainSingle(issue => issue.Code == "ownerEditDenied");
        writer.ApplyEditsCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(1);
        store.CreateSubmissionCalls.Should().Be(1);
        await reader.Received(1).QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(FormSubmissionOperations.Update)]
    [InlineData(FormSubmissionOperations.Delete)]
    public async Task SubmitAsync_OwnerMutation_CarriesAtomicOwnerGuard(string operation)
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(allowedOperations: [operation]);
        var writer = new FakeFeatureWriter
        {
            Result = operation == FormSubmissionOperations.Update
                ? FeatureEditResult.Success(0, 1, 0)
                : FeatureEditResult.Success(0, 0, 1)
        };
        var reader = ReaderWithOwner("field-user");
        var service = CreateService(store, writer, new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy });
        var context = CreateContext(CreateSubmission($"owner-{operation}", operation, targetFeatureId: 101), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        writer.ApplyEditsCalls.Should().Be(1);
        var batch = writer.LastBatch ?? throw new InvalidOperationException("The owner mutation did not reach the writer.");
        batch.OwnerGuards.Should().ContainSingle()
            .Which.Should().Be(new OwnerEditGuard(101, "owner", "field-user"));
        if (operation == FormSubmissionOperations.Update)
        {
            batch.Updates.Should().ContainSingle();
            batch.Updates[0].Attributes["owner"].Should().Be("field-user");
        }
    }

    [UnitTest]
    public async Task SubmitAsync_AdminAndDisabledPolicy_BypassStoredOwner()
    {
        using var requestServices = CreateRequestServices();
        var reader = ReaderWithOwner("another-user");
        var adminStore = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var adminWriter = new FakeFeatureWriter();
        var adminService = CreateService(adminStore, adminWriter, new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy });
        var adminContext = CreateContext(CreateSubmission("admin-update", FormSubmissionOperations.Update, targetFeatureId: 101), requestServices);
        adminContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "form-admin"), new Claim("roles", "admin")], "test"));

        var adminResult = await adminService.SubmitAsync(adminContext, adminStore.PackageVersion.FormId);
        await adminResult.ExecuteAsync(adminContext);

        adminContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        adminWriter.ApplyEditsCalls.Should().Be(1);
        var adminBatch = adminWriter.LastBatch ?? throw new InvalidOperationException("The admin mutation did not reach the writer.");
        adminBatch.OwnerGuards.IsDefaultOrEmpty.Should().BeTrue();

        var disabledStore = new FakeFormPackageStore(allowedOperations: [FormSubmissionOperations.Update]);
        var disabledWriter = new FakeFeatureWriter();
        var disabledService = CreateService(
            disabledStore,
            disabledWriter,
            new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy with { Enabled = false } });
        var disabledContext = CreateContext(CreateSubmission("disabled-update", FormSubmissionOperations.Update, targetFeatureId: 101), requestServices);

        var disabledResult = await disabledService.SubmitAsync(disabledContext, disabledStore.PackageVersion.FormId);
        await disabledResult.ExecuteAsync(disabledContext);

        disabledContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        disabledWriter.ApplyEditsCalls.Should().Be(1);
        var disabledBatch = disabledWriter.LastBatch ?? throw new InvalidOperationException("The disabled-policy mutation did not reach the writer.");
        disabledBatch.OwnerGuards.IsDefaultOrEmpty.Should().BeTrue();
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_Create_StampsAuthenticatedOwner()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter();
        var reader = ReaderWithOwner("another-user");
        var service = CreateService(store, writer, new() { FeatureReader = reader, OwnerPolicy = EnabledOwnerPolicy });
        var context = CreateContext(CreateSubmission("owner-create"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        writer.ApplyEditsCalls.Should().Be(1);
        var batch = writer.LastBatch ?? throw new InvalidOperationException("The create did not reach the writer.");
        batch.Creates.Should().ContainSingle();
        batch.Creates[0].Attributes["owner"].Should().Be("field-user");
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitAsync_WhenRequestAbortedAfterEdit_PersistsTerminalResponseWithServerToken()
    {
        using var requestAbort = new CancellationTokenSource();
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = requestAbort.Cancel
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("client-cancel-1", "Create"), requestServices, requestAbort.Token);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        store.CompleteCalls.Should().Be(1);
        store.CompleteTokenWasCanceled.Should().BeFalse();
        store.CompletedResponse.Should().NotBeNull();
        store.CompletedResponse!.Status.Should().Be("accepted");
        store.CompletedResponse.TargetFeatureId.Should().Be(101);
        writer.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_WhenIdempotencyClaimLost_ReturnsPendingConflictWithoutApplyingEdit()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore
        {
            ClaimResult = false
        };
        var writer = new FakeFeatureWriter();
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("claim-lost-1"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        writer.ApplyEditsCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(0);
        store.GetSubmissionByIdempotencyCalls.Should().Be(2);
    }

    [UnitTest]
    public async Task SubmitAsync_WhenFeatureEditFails_DoesNotUploadAttachments()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Update],
            attachmentFieldRequired: false);
        var writer = new FakeFeatureWriter
        {
            Result = FeatureEditResult.Rollback(updateResults: ImmutableArray.Create(EditOperationResult.Failure("conflict", objectId: 101)))
        };
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var context = CreateMultipartContext(
            CreateSubmission(
                "edit-fail-attachment-1",
                FormSubmissionOperations.Update,
                includeAttachment: true,
                targetFeatureId: 101),
            requestServices,
            CreateFormFile());

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("failed");
        body.TargetFeatureId.Should().Be(101);
        body.AttachmentOutcomes.Should().BeEmpty();
        body.Retry.Should().NotBeNull();
        attachmentStore.ListCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
        store.CompletedResponse!.Status.Should().Be("failed");
    }

    [UnitTest]
    public async Task SubmitAsync_WhenJsonHasNullValueAndAttachmentCollections_ReturnsControlledRejection()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter();
        var service = CreateService(store, writer);
        var context = CreateJsonContext(
            """
            {
              "idempotencyKey": "null-collections-1",
              "operation": "create",
              "clientId": "field-client-1",
              "values": null,
              "geometry": { "x": -157.8583, "y": 21.3069, "spatialReference": { "wkid": 4326 } },
              "attachments": null
            }
            """,
            requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        writer.ApplyEditsCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WithDuplicateMultipartPartName_ReturnsRejectedValidationResponse()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Create],
            attachmentFieldRequired: false);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var context = CreateMultipartContext(
            CreateSubmission("duplicate-part-1", includeAttachment: true),
            requestServices,
            CreateFormFile(fileName: "first.png"),
            CreateFormFile(fileName: "second.png"));

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentPartNameDuplicate");
        body.AttachmentOutcomes.Should().ContainSingle(outcome =>
            outcome.Status == "rejected" &&
            outcome.FieldId == "photo");
        writer.ApplyEditsCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WithUnderreportedMultipartSizes_ReturnsRejectedByActualTotal()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Create],
            attachmentFieldRequired: false,
            maxAttachmentBytes: 2_000_000,
            maxTotalBytes: 1_000_000,
            fieldAttachmentMaxCount: 2);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var request = CreateSubmission(
            "underreported-total-1",
            attachments:
            [
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "photo-1",
                    FieldId = "photo",
                    PartName = "photo-1",
                    Filename = "photo-1.png",
                    ContentType = "image/png",
                    SizeBytes = 1
                },
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "photo-2",
                    FieldId = "photo",
                    PartName = "photo-2",
                    Filename = "photo-2.png",
                    ContentType = "image/png",
                    SizeBytes = 1
                }
            ]);
        var context = CreateMultipartContext(
            request,
            requestServices,
            CreateFormFile(partName: "photo-1", fileName: "photo-1.png", byteLength: 900_000),
            CreateFormFile(partName: "photo-2", fileName: "photo-2.png", byteLength: 900_000));

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentTotalSizeExceeded");
        body.ValidationIssues.Should().NotContain(issue => issue.Code == "attachmentSizeInvalid");
        body.AttachmentOutcomes.Should().HaveCount(2);
        writer.ApplyEditsCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WithUnsafeDescriptorFilename_ReturnsRejectedBeforeUpload()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Create],
            attachmentFieldRequired: false);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var request = CreateSubmission(
            "unsafe-descriptor-name-1",
            attachments:
            [
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "photo-1",
                    FieldId = "photo",
                    PartName = "photo-file",
                    Filename = "photo.exe",
                    ContentType = "image/png",
                    SizeBytes = 100
                }
            ]);
        var context = CreateMultipartContext(request, requestServices, CreateFormFile(fileName: "photo.png"));

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentSecurityRejected");
        writer.ApplyEditsCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WithRejectedDuplicateAttachmentIds_RecordsEachDescriptorPart()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Create],
            attachmentFieldRequired: false,
            fieldAttachmentMaxCount: 2);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var request = CreateSubmission(
            "duplicate-client-attachment-id-1",
            attachments:
            [
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "photo-1",
                    FieldId = "photo",
                    PartName = "missing-photo-1",
                    Filename = "photo-1.png",
                    ContentType = "image/png",
                    SizeBytes = 100
                },
                new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = "photo-1",
                    FieldId = "photo",
                    PartName = "missing-photo-2",
                    Filename = "photo-2.png",
                    ContentType = "image/png",
                    SizeBytes = 100
                }
            ]);
        var context = CreateMultipartContext(request, requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.AttachmentOutcomes.Should().HaveCount(2);
        store.RecordedAttachmentDescriptors.Select(static descriptor => descriptor.PartName)
            .Should().Equal("missing-photo-1", "missing-photo-2");
        writer.ApplyEditsCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SRV_INF_006_WhenEditOutcomeIsUnknown_PreservesClaimAsTerminalFailure()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = () => throw new OperationCanceledException("Post-claim timeout.")
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("timeout-retry-1", "Create"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        // Client gets a 500 with a fresh response (not a replay)
        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("failed");
        body.Retry!.Retryable.Should().BeFalse();
        body.IdempotentReplay.Should().BeFalse();

        store.DeleteCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(1);
        store.CompletedResponse!.Retry!.Retryable.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SubmitAsync_UnknownOutcomeWithoutUsableKey_DoesNotPromiseReplay(string? idempotencyKey)
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = () => throw new OperationCanceledException("Lost acknowledgement.")
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission(idempotencyKey), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = ReadResponseBody(context);
        body.Retry!.Retryable.Should().BeFalse();
        body.Retry.Reason.Should().Contain("replay protection is unavailable").And.Contain("Reconcile");
        body.Retry.Reason.Should().NotContain("Reuse this idempotency key");
        body.EditOutcome!.Error.Should().NotContain("will not be re-executed");
        store.GetSubmissionByIdempotencyCalls.Should().Be(0);
        writer.ApplyEditsCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_AttachmentCancellationAfterSuccessfulEdit_PreservesKnownResultOnReplay()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(includeAttachment: true, attachmentFieldRequired: false);
        var writer = new FakeFeatureWriter();
        var attachments = new RecordingAttachmentStore
        {
            OnUpload = () => throw new OperationCanceledException("Attachment timed out.")
        };
        var service = CreateService(store, writer, new() { AttachmentStore = attachments });
        var request = CreateSubmission("attachment-timeout", includeAttachment: true);
        var context = CreateMultipartContext(request, requestServices, CreateFormFile());

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("failed");
        body.EditOutcome!.Succeeded.Should().BeTrue();
        body.EditOutcome.Created.Should().Be(1);
        body.EditOutcome.Error.Should().BeNull();
        body.TargetFeatureId.Should().Be(101);
        body.Retry!.Reason.Should().Contain("feature edit completed").And.NotContain("may have committed");
        store.DeleteCalls.Should().Be(0);

        var replayContext = CreateMultipartContext(request, requestServices, CreateFormFile());
        var replay = await service.SubmitAsync(replayContext, store.PackageVersion.FormId);
        await replay.ExecuteAsync(replayContext);
        var replayBody = ReadResponseBody(replayContext);
        replayBody.IdempotentReplay.Should().BeTrue();
        replayBody.EditOutcome.Should().BeEquivalentTo(body.EditOutcome);
        writer.ApplyEditsCalls.Should().Be(1);
        attachments.UploadCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_ReadOnlyProviderRejectsWrite_AnswersClientErrorAndReleasesClaim()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = () => throw new ReadOnlyFeatureWriteException("Provider is read-only.")
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("readonly-retry"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        var body = ReadResponseBody(context);
        body.Retry!.Retryable.Should().BeFalse("resending cannot succeed until the target layer is republished");
        body.Retry.Reason.Should().Contain("does not accept edits").And.NotContain("Provider is read-only.");
        body.EditOutcome!.Succeeded.Should().BeFalse();
        body.EditOutcome.Error.Should().Be("Submission could not be applied.");
        store.DeleteCalls.Should().Be(1);
        store.CompleteCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SubmitAsync_WhenWriterOutcomeIsUnknown_PreservesClaimAndReturns500()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = () => throw new InvalidOperationException("Simulated server fault.")
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("fault-retry-1", "Create"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("failed");
        body.Retry!.Retryable.Should().BeFalse();
        body.IdempotentReplay.Should().BeFalse();

        store.DeleteCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_WhenUnknownEditOutcomeCompletionFails_StillReturns500WithoutThrowing()
    {
        // When terminal persistence itself throws, the service must retain the pending claim and
        // still return 500 rather than replacing the original failure with an unhandled exception.
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore
        {
            CompleteShouldThrow = true
        };
        var writer = new FakeFeatureWriter
        {
            OnApplyEdits = () => throw new InvalidOperationException("Simulated server fault.")
        };
        var service = CreateService(store, writer);
        var context = CreateContext(CreateSubmission("fault-delete-fail-1", "Create"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("failed");
        store.DeleteCalls.Should().Be(0);
        store.CompleteCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task SubmitAsync_WithDeleteAttachmentDescriptor_ReturnsRejectedWithoutEditing()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(
            includeAttachment: true,
            allowedOperations: [FormSubmissionOperations.Delete],
            attachmentFieldRequired: true);
        var writer = new FakeFeatureWriter();
        var attachmentStore = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new() { AttachmentStore = attachmentStore });
        var context = CreateMultipartContext(
            CreateSubmission(
                "delete-attachment-1",
                FormSubmissionOperations.Delete,
                includeAttachment: true,
                targetFeatureId: 101),
            requestServices,
            CreateFormFile());

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = ReadResponseBody(context);
        body.Status.Should().Be("rejected");
        body.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentsNotAllowedForDelete");
        writer.ApplyEditsCalls.Should().Be(0);
        attachmentStore.UploadCalls.Should().Be(0);
    }

    private sealed record ServiceDependencies
    {
        public IAttachmentStore? AttachmentStore { get; init; }

        public IFeatureReader? FeatureReader { get; init; }

        public MetadataV2OwnerEditPolicy? OwnerPolicy { get; init; }

        public MetadataV2ObjectEditing? Editing { get; init; }

        public MetadataV2FieldDomain? NameDomain { get; init; }

        public MetadataV2Subtypes? Subtypes { get; init; }

        public IFeatureChangeEventPublisher? EventPublisher { get; init; }
    }

    private static FormSubmissionEdits CreateEdits(
        IFeatureReader reader,
        FakeFeatureWriter writer,
        IFeatureChangeEventPublisher? publisher = null)
        => new(
            new FormTargetStore(new PassThroughEditProcessor(), reader, writer),
            new FeatureMutationEventService(publisher ?? Substitute.For<IFeatureChangeEventPublisher>()),
            NullLogger<FormSubmissionEdits>.Instance);

    private static FormSubmissionService CreateService(
        FakeFormPackageStore store,
        FakeFeatureWriter writer,
        ServiceDependencies? dependencies = null)
    {
        var targetMetadataResolver = new FormTargetMetadataResolver(
            CreateMetadataProvider(dependencies));
        return new FormSubmissionService(
            store,
            new FormPackageValidator(targetMetadataResolver, Options.Create(CreateLimitsOptions())),
            targetMetadataResolver,
            CreateEdits(dependencies?.FeatureReader ?? ReaderHoldingTheStoredRow(), writer, dependencies?.EventPublisher),
            dependencies?.AttachmentStore ?? new RecordingAttachmentStore(),
            Options.Create(CreateLimitsOptions()),
            Options.Create(new FileUploadSecurityOptions()),
            NullAuditLog.Instance,
            NullLogger<FormSubmissionService>.Instance);
    }

    private const string TargetServiceName = "test";
    private const int TargetLayerId = 0;

    private static IFeatureReader ReaderHoldingTheStoredRow()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(TargetLayerId, StoredFeatureId, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(StoredFeatureId, null, ImmutableDictionary<string, object?>.Empty));
        return reader;
    }

    private static IFeatureReader ReaderWithOwner(string owner)
    {
        var stored = Feature.Create(101, null, ImmutableDictionary<string, object?>.Empty.Add("owner", owner));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(TargetLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        reader.GetAsync(TargetLayerId, stored.Id, Arg.Any<CancellationToken>()).Returns(stored);
        return reader;
    }

    private static TestMetadataV2GraphProvider CreateMetadataProvider(ServiceDependencies? target = null)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddConnection("managed", "Managed")
            .AddResource(
                "resource-inspections",
                "Inspections",
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Editable = true },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255, Editable = true, Domain = target?.NameDomain },
                    new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String, Length = 255, Editable = true },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Editable = false }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    GeometryType = MetadataV2GeometryType.Point,
                    SpatialReference = new MetadataV2SpatialReference
                    {
                        Srid = 4326,
                        Crs = "EPSG:4326",
                        IsGeographic = true
                    },
                    PrimaryGeometryField = "shape"
                },
                annotations: new Dictionary<string, string>
                {
                    ["honua.io/attachments"] = bool.TrueString
                })
            .AddStorageBinding(
                "binding-inspections",
                "resource-inspections",
                "inspections",
                "managed",
                storageLayerId: TargetLayerId)
            .AddService(
                "service-test",
                TargetServiceName,
                protocols: ["FeatureServer"],
                options: new Dictionary<string, JsonElement>
                {
                    ["capabilities"] = JsonArray(["Query", "Extract", "Create", "Update", "Delete"])
                })
            .AddPublication(
                "publication-inspections",
                "service-test",
                "resource-inspections",
                layerIndex: TargetLayerId,
                storageBindingId: "binding-inspections",
                publicationType: MetadataV2LayerType.EsriFeatureLayer);
        if (target?.Subtypes is { } subtypes)
        {
            builder.WithSubtypes("resource-inspections", subtypes);
        }

        return WithTargetSettings(builder, target?.OwnerPolicy, target?.Editing).BuildProvider();
    }

    private static TestMetadataV2GraphBuilder WithTargetSettings(
        TestMetadataV2GraphBuilder builder,
        MetadataV2OwnerEditPolicy? ownerPolicy,
        MetadataV2ObjectEditing? editing)
    {
        if (ownerPolicy is not null)
        {
            builder.WithOwnerEditPolicy("resource-inspections", ownerPolicy);
        }

        return editing is null ? builder : builder.WithEditing("resource-inspections", editing);
    }

    private static JsonElement JsonArray(IEnumerable<string> values)
        => JsonSerializer.SerializeToElement(values);

    private static ServiceProvider CreateRequestServices(IFeatureEditHooks? editHooks = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions
        {
            DataEditorRoles = ["data-editor"]
        }));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        if (editHooks is not null)
        {
            services.AddSingleton(editHooks);
        }

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(
        FormSubmissionRequest request,
        IServiceProvider requestServices,
        CancellationToken requestAborted = default)
        => CreateJsonContext(
            JsonSerializer.Serialize(request, FormPackageJsonContext.Default.FormSubmissionRequest),
            requestServices,
            requestAborted);

    private static DefaultHttpContext CreateJsonContext(
        string payload,
        IServiceProvider requestServices,
        CancellationToken requestAborted = default)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = requestServices,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "field-user"),
                new Claim("roles", "data-editor")
            ], "test")),
            Response =
            {
                Body = new MemoryStream()
            }
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.RequestAborted = requestAborted;
        return context;
    }

    private static DefaultHttpContext CreateMultipartContext(
        FormSubmissionRequest request,
        IServiceProvider requestServices,
        params IFormFile[] files)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = requestServices,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "field-user"),
                new Claim("roles", "data-editor")
            ], "test")),
            Response =
            {
                Body = new MemoryStream()
            }
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "multipart/form-data; boundary=test-boundary";
        var formFiles = new FormFileCollection();
        foreach (var file in files)
        {
            formFiles.Add(file);
        }

        var form = new FormCollection(
            new Dictionary<string, StringValues>(StringComparer.Ordinal)
            {
                ["submission"] = JsonSerializer.Serialize(request, FormPackageJsonContext.Default.FormSubmissionRequest)
            },
            formFiles);
        context.Features.Set<IFormFeature>(new FormFeature(form));
        return context;
    }

    private static FormSubmissionResponse ReadResponseBody(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        return JsonSerializer.Deserialize(
            context.Response.Body,
            FormPackageJsonContext.Default.FormSubmissionResponse)!;
    }

    private static FormFile CreateFormFile(
        string partName = "photo-file",
        string fileName = "photo.png",
        string contentType = "image/png",
        int? byteLength = null)
    {
        var bytes = byteLength is int length
            ? new byte[length]
            : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");
        // The FormFile must retain this in-memory stream after the helper returns.
        var stream = new Honua.TestKit.CallerOwnedMemoryStream(bytes);
        var file = new FormFile(stream, 0, stream.Length, partName, fileName)
        {
            Headers = new HeaderDictionary()
        };
        file.ContentType = contentType;
        return file;
    }

    private static LimitsOptions CreateLimitsOptions()
        => new()
        {
            Attachments = new AttachmentLimits
            {
                MaxAttachmentSize = 5_000_000,
                MaxAttachmentsPerFeature = 5,
                MaxTotalAttachmentSize = 20_000_000,
                AllowedMimeTypes = "image/*,application/pdf"
            }
        };

    private static FormSubmissionRequest CreateSubmission(
        string? idempotencyKey,
        string operation = FormSubmissionOperations.Create,
        bool includeAttachment = false,
        long? targetFeatureId = null,
        FormSubmissionAttachmentDescriptor[]? attachments = null)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            Operation = operation,
            TargetFeatureId = targetFeatureId,
            ClientId = "field-client-1",
            Values = new Dictionary<string, JsonElement>
            {
                ["name"] = Json(JsonSerializer.Serialize("Inspection"))
            },
            Geometry = Json("""{"x":-157.8583,"y":21.3069,"spatialReference":{"wkid":4326}}"""),
            Attachments = attachments ?? (includeAttachment
                ?
                [
                    new FormSubmissionAttachmentDescriptor
                    {
                        ClientAttachmentId = "photo-1",
                        FieldId = "photo",
                        PartName = "photo-file",
                        Filename = "photo.png",
                        ContentType = "image/png"
                    }
                ]
                : [])
        };

    private static FormPackageVersion CreatePackageVersion(
        bool includeAttachment = false,
        string[]? allowedOperations = null,
        bool attachmentFieldRequired = false,
        long maxAttachmentBytes = 1_000_000,
        long maxTotalBytes = 2_000_000,
        int fieldAttachmentMaxCount = 1)
        => new()
        {
            FormId = "inspection",
            Version = 1,
            Status = FormPackageStatus.Published,
            ContentHash = "content-hash",
            PolicyHash = "policy-hash",
            Package = new FormPackageDocument
            {
                FormId = "inspection",
                Title = "Inspection Form",
                Target = new FormTargetDefinition
                {
                    ServiceId = TargetServiceName,
                    LayerId = TargetLayerId
                },
                Sections =
                [
                    new FormSectionDefinition
                    {
                        SectionId = "main",
                        Label = "Main",
                        FieldIds = includeAttachment ? ["name", "photo"] : ["name"]
                    }
                ],
                Fields = includeAttachment
                    ?
                    [
                    new FormFieldDefinition
                    {
                        FieldId = "name",
                        Label = "Name",
                        Type = "text",
                        TargetField = "name",
                        Required = true,
                        SectionId = "main"
                    },
                    new FormFieldDefinition
                    {
                        FieldId = "photo",
                        Label = "Photo",
                        Type = "attachment",
                        Required = attachmentFieldRequired,
                        SectionId = "main"
                    }
                    ]
                    :
                    [
                    new FormFieldDefinition
                    {
                        FieldId = "name",
                        Label = "Name",
                        Type = "text",
                        TargetField = "name",
                        Required = true,
                        SectionId = "main"
                    }
                    ],
                SubmitPolicy = new FormSubmitPolicy
                {
                    AllowedOperations = allowedOperations ?? [FormSubmissionOperations.Create],
                    RequiresGeometry = true,
                    AllowAttachments = includeAttachment
                },
                AttachmentPolicy = includeAttachment
                    ? new FormAttachmentPolicy
                    {
                        Enabled = true,
                        MaxAttachmentsPerSubmission = 2,
                        MaxAttachmentBytes = maxAttachmentBytes,
                        MaxTotalBytes = maxTotalBytes,
                        AllowedContentTypes = ["image/png"],
                        Fields =
                        [
                            new FormFieldAttachmentPolicy
                            {
                                FieldId = "photo",
                                Required = attachmentFieldRequired,
                                MaxCount = fieldAttachmentMaxCount,
                                AllowedContentTypes = ["image/png"]
                            }
                        ]
                    }
                    : new FormAttachmentPolicy()
            }
        };

    private static JsonElement Json(string json)
        => JsonElement.Parse(json);

    private sealed class FakeFormPackageStore : IFormPackageStore
    {
        public FakeFormPackageStore(FormPackageVersion packageVersion)
        {
            PackageVersion = packageVersion;
        }

        public FakeFormPackageStore(
            bool includeAttachment = false,
            string[]? allowedOperations = null,
            bool attachmentFieldRequired = false,
            long maxAttachmentBytes = 1_000_000,
            long maxTotalBytes = 2_000_000,
            int fieldAttachmentMaxCount = 1)
        {
            PackageVersion = CreatePackageVersion(
                includeAttachment,
                allowedOperations,
                attachmentFieldRequired,
                maxAttachmentBytes,
                maxTotalBytes,
                fieldAttachmentMaxCount);
        }

        public FormPackageVersion PackageVersion { get; }

        public bool ClaimResult { get; init; } = true;

        public int CreateSubmissionCalls { get; private set; }

        public int CompleteCalls { get; private set; }

        public bool CompleteTokenWasCanceled { get; private set; }

        public bool CompleteShouldThrow { get; init; }

        public FormSubmissionResponse? CompletedResponse { get; private set; }

        public int GetSubmissionByIdempotencyCalls { get; private set; }

        public List<FormSubmissionAttachmentDescriptor> RecordedAttachmentDescriptors { get; } = [];

        public List<FormSubmissionAttachmentOutcome> RecordedAttachmentOutcomes { get; } = [];

        private string? LastRequestHash { get; set; }

        public Task<FormPackageSummary[]> ListPackagesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public FormPackageVersion[] Versions { get; init; } = [];

        public bool HasReleasedVersion { get; init; } = true;

        public Task<FormPackageVersion?> GetCurrentVersionAsync(
            string formId,
            string status,
            CancellationToken cancellationToken = default)
            => Task.FromResult(HasReleasedVersion ? PackageVersion : null);

        public Task<FormPackageVersion?> GetVersionAsync(
            string formId,
            int version,
            CancellationToken cancellationToken = default)
            => Task.FromResult<FormPackageVersion?>(PackageVersion);

        public Task<FormPackageVersion[]> ListVersionsAsync(
            string formId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Versions);

        public Task<FormPackageVersion> SaveDraftAsync(
            FormPackageDocument package,
            string actor,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FormPackageVersion?> UpdateDraftAsync(
            string formId,
            int version,
            FormPackageDocument package,
            string expectedETag,
            string actor,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FormPackageVersion?> StoreValidationAsync(
            string formId,
            int version,
            FormPackageValidationResult validation,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FormPackageVersion?> PublishAsync(
            FormPackagePublishRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FormPackageVersion?> ReopenAsync(
            string formId,
            int publishedVersion,
            string actor,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FormSubmissionRecord?> GetSubmissionByIdempotencyAsync(
            string formId,
            int formVersion,
            string actorHash,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            GetSubmissionByIdempotencyCalls++;
            if (CompletedResponse is not null)
            {
                return Task.FromResult<FormSubmissionRecord?>(new FormSubmissionRecord
                {
                    SubmissionId = CompletedResponse.SubmissionId,
                    RequestHash = LastRequestHash ?? string.Empty,
                    Status = CompletedResponse.Status,
                    Response = CompletedResponse
                });
            }
            if (GetSubmissionByIdempotencyCalls == 1)
            {
                return Task.FromResult<FormSubmissionRecord?>(null);
            }

            return Task.FromResult<FormSubmissionRecord?>(new FormSubmissionRecord
            {
                SubmissionId = Guid.NewGuid(),
                RequestHash = LastRequestHash ?? string.Empty,
                Status = "pending"
            });
        }

        public Task<bool> CreateSubmissionAsync(
            Guid submissionId,
            string? idempotencyKey,
            string actorHash,
            string requestHash,
            FormPackageVersion packageVersion,
            FormSubmissionRequest request,
            string status,
            CancellationToken cancellationToken = default)
        {
            CreateSubmissionCalls++;
            LastRequestHash = requestHash;
            return Task.FromResult(ClaimResult);
        }

        public Task CompleteSubmissionAsync(
            Guid submissionId,
            FormSubmissionResponse response,
            string status,
            CancellationToken cancellationToken = default)
        {
            CompleteCalls++;
            if (CompleteShouldThrow)
            {
                throw new InvalidOperationException("Simulated completion failure.");
            }
            CompleteTokenWasCanceled = cancellationToken.IsCancellationRequested;
            if (CompleteTokenWasCanceled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            CompletedResponse = response;
            return Task.CompletedTask;
        }

        public Task RecordAttachmentOutcomeAsync(
            Guid submissionId,
            FormSubmissionAttachmentDescriptor descriptor,
            FormSubmissionAttachmentOutcome outcome,
            FormPackageVersion packageVersion,
            CancellationToken cancellationToken = default)
        {
            RecordedAttachmentDescriptors.Add(descriptor);
            RecordedAttachmentOutcomes.Add(outcome);
            return Task.CompletedTask;
        }

        public int DeleteCalls { get; private set; }

        public bool DeleteShouldThrow { get; init; }

        public Task<bool> DeleteSubmissionAsync(
            Guid submissionId,
            CancellationToken cancellationToken = default)
        {
            DeleteCalls++;
            if (DeleteShouldThrow)
            {
                throw new InvalidOperationException("Simulated delete failure.");
            }

            return Task.FromResult(true);
        }
    }

    private sealed class PassThroughEditProcessor : IEditProcessor
    {
        public EditValidationResult ValidateEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => EditValidationResult.Success();

        public UnifiedEditRequest OptimizeEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => editRequest;

        public FeatureEditBatch ToFeatureEditBatch(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => FeatureEditBatch.Create(
                creates: editRequest.Creates is { } creates
                    ? creates.Select(static feature => Feature.Create(0, feature.Geometry,
                        feature.Attributes ?? ImmutableDictionary<string, object?>.Empty)).ToImmutableArray()
                    : ImmutableArray<Feature>.Empty,
                updates: editRequest.Updates is { } updates
                    ? updates.Select(static feature => Feature.Create(feature.ObjectId!.Value, feature.Geometry,
                        feature.Attributes ?? ImmutableDictionary<string, object?>.Empty) with
                    {
                        PreserveOmittedMaskedAttributes = feature.UpdateMode != EditUpdateMode.Replace,
                    })
                        .ToImmutableArray()
                    : ImmutableArray<Feature>.Empty,
                deletes: editRequest.Deletes ?? ImmutableArray<long>.Empty);

        public TransactionValidationResult ValidateTransaction(EditTransaction transaction, MetadataV2Object resource)
            => TransactionValidationResult.Success();

        public EditExecutionStrategy DetermineExecutionStrategy(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => new();

        public Task<EditPerformanceEstimate> EstimatePerformanceAsync(
            UnifiedEditRequest editRequest,
            MetadataV2Object resource,
            CancellationToken cancellationToken)
            => Task.FromResult(new EditPerformanceEstimate());
    }

    private sealed class FakeFeatureWriter : IFeatureWriter
    {
        public int ApplyEditsCalls { get; private set; }

        public FeatureEditBatch? LastBatch { get; private set; }

        public Action? OnApplyEdits { get; init; }

        public Queue<FeatureEditResult> ResultsBeforeFinal { get; init; } = [];

        public FeatureEditResult Result { get; init; } = FeatureEditResult.Success(1, 0, 0, ImmutableArray.Create(101L));

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            ApplyEditsCalls++;
            LastBatch = editBatch;
            OnApplyEdits?.Invoke();
            return Task.FromResult(ResultsBeforeFinal.TryDequeue(out var earlier) ? earlier : Result);
        }
    }

    private sealed class RecordingAttachmentStore : IAttachmentStore
    {
        public int ListCalls { get; private set; }

        public int UploadCalls { get; private set; }

        public List<string?> UploadedKeywords { get; } = [];

        public Action? OnUpload { get; init; }

        public Task<Attachment?> GetAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => Task.FromResult<Attachment?>(null);

        public Task<Attachment[]> ListAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(Array.Empty<Attachment>());
        }

        public Task<Attachment> CreateAsync(int layerId, long featureId, Attachment attachment, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Attachment> UpdateAsync(int layerId, long featureId, Attachment attachment, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Attachment> UpdateKeywordsAsync(int layerId, long featureId, long attachmentId, string? keywords, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Attachment> ReplaceAsync(
            int layerId,
            long featureId,
            long attachmentId,
            string filename,
            string contentType,
            Stream content,
            string? keywords = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Attachment> UploadAsync(
            int layerId,
            long featureId,
            string filename,
            string contentType,
            Stream content,
            string? keywords = null,
            CancellationToken cancellationToken = default)
        {
            UploadCalls++;
            UploadedKeywords.Add(keywords);
            OnUpload?.Invoke();
            return Task.FromResult(Attachment.Create(
                UploadCalls,
                featureId,
                layerId,
                filename,
                contentType,
                content.Length,
                DateTime.UtcNow,
                $"memory/{UploadCalls}",
                keywords));
        }

        public Task<AttachmentContent?> DownloadAsync(int layerId, long featureId, long attachmentId, CancellationToken cancellationToken = default)
            => Task.FromResult<AttachmentContent?>(null);
    }
}
