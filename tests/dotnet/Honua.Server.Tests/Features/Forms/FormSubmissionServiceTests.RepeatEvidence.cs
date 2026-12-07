// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    private static readonly byte[] _pngRowOne = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");

    private static readonly byte[] _pngRowTwo = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [UnitTest]
    public async Task SubmitAsync_WithRepeatRowAttachments_ReturnsCorrelatedIdsHashesAndReplaysIdentically()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(CreateRepeatAttachmentPackageVersion());
        var writer = new FakeFeatureWriter();
        var attachments = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new ServiceDependencies { AttachmentStore = attachments });

        var hashes = (Convert.ToHexStringLower(SHA256.HashData(_pngRowOne)), Convert.ToHexStringLower(SHA256.HashData(_pngRowTwo)));
        var submission = CreateRepeatAttachmentSubmission("repeat-replay-key", hashes.Item1, hashes.Item2);

        var firstContext = CreateRepeatMultipartContext(submission, requestServices);
        var first = await ExecuteAndReadResponseAsync(firstContext, await service.SubmitAsync(firstContext, store.PackageVersion.FormId));
        AssertAcceptedRepeatSubmission(firstContext, first, hashes);
        attachments.UploadedKeywords.Should().Equal(
            "field=defect_photo;repeatField=defects;repeatRow=row-alpha",
            "field=defect_photo;repeatField=defects;repeatRow=row-beta");

        var replayContext = CreateRepeatMultipartContext(submission, requestServices);
        var replay = await ExecuteAndReadResponseAsync(replayContext, await service.SubmitAsync(replayContext, store.PackageVersion.FormId));
        replayContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        replay.IdempotentReplay.Should().BeTrue();
        replay.RepeatRowIds!["defects"].Should().Equal("row-alpha", "row-beta");
        replay.AttachmentOutcomes.Should().BeEquivalentTo(first.AttachmentOutcomes);
        writer.ApplyEditsCalls.Should().Be(1);
        attachments.UploadCalls.Should().Be(2);
    }

    [UnitTest]
    public async Task SubmitAsync_WithMismatchedAttachmentSha256_RejectsWithoutMutatingFeature()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore(CreateRepeatAttachmentPackageVersion());
        var writer = new FakeFeatureWriter();
        var attachments = new RecordingAttachmentStore();
        var service = CreateService(store, writer, new ServiceDependencies { AttachmentStore = attachments });

        var badHash = new string('0', 64);
        var hashTwo = Convert.ToHexStringLower(SHA256.HashData(_pngRowTwo));
        var submission = CreateRepeatAttachmentSubmission("repeat-bad-hash", badHash, hashTwo);

        var context = CreateRepeatMultipartContext(submission, requestServices);
        var response = await ExecuteAndReadResponseAsync(context, await service.SubmitAsync(context, store.PackageVersion.FormId));

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        response.Status.Should().Be("rejected");
        response.ValidationIssues.Should().Contain(issue => issue.Code == "attachmentChecksumMismatch");
        response.AttachmentOutcomes.Should().ContainSingle(outcome =>
            outcome.ClientAttachmentId == "att-alpha" &&
            outcome.RepeatFieldId == "defects" &&
            outcome.RepeatRowId == "row-alpha" &&
            outcome.Status == "rejected");
        writer.ApplyEditsCalls.Should().Be(0);
        attachments.UploadCalls.Should().Be(0);
    }

    private static void AssertAcceptedRepeatSubmission(
        HttpContext context,
        FormSubmissionResponse response,
        (string HashOne, string HashTwo) hashes)
    {
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        response.Status.Should().Be("accepted");
        response.IdempotentReplay.Should().BeFalse();
        response.RepeatRowIds.Should().ContainKey("defects");
        response.RepeatRowIds!["defects"].Should().Equal("row-alpha", "row-beta");
        response.AttachmentOutcomes.Should().HaveCount(2);
        response.AttachmentOutcomes[0].Should().Match<FormSubmissionAttachmentOutcome>(o =>
            o.ClientAttachmentId == "att-alpha" && o.FieldId == "defect_photo" &&
            o.RepeatFieldId == "defects" && o.RepeatRowId == "row-alpha" &&
            o.Sha256 == hashes.HashOne && o.AttachmentId == 1 && o.Status == "accepted");
        response.AttachmentOutcomes[1].Should().Match<FormSubmissionAttachmentOutcome>(o =>
            o.ClientAttachmentId == "att-beta" && o.FieldId == "defect_photo" &&
            o.RepeatFieldId == "defects" && o.RepeatRowId == "row-beta" &&
            o.Sha256 == hashes.HashTwo && o.AttachmentId == 2 && o.Status == "accepted");
    }

    private static FormPackageVersion CreateRepeatAttachmentPackageVersion()
        => new()
        {
            FormId = "repeat-photo-form",
            Version = 1,
            Status = FormPackageStatus.Published,
            ContentHash = "content-hash",
            PolicyHash = "policy-hash",
            ETag = "\"etag\"",
            Package = new FormPackageDocument
            {
                FormId = "repeat-photo-form",
                Title = "Repeat Photo Inspection",
                Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
                Sections =
                [
                    new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] },
                    new FormSectionDefinition { SectionId = "defects", Label = "Defects", Repeatable = true, FieldIds = ["defect_photo"] }
                ],
                Fields =
                [
                    new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" },
                    new FormFieldDefinition { FieldId = "defect_photo", Label = "Defect Photo", Type = "attachment", SectionId = "defects" }
                ],
                SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], RequiresGeometry = true, AllowAttachments = true },
                AttachmentPolicy = CreateRepeatPolicy()
            }
        };

    private static FormAttachmentPolicy CreateRepeatPolicy()
        => new()
        {
            Enabled = true,
            MaxAttachmentsPerSubmission = 4,
            MaxAttachmentBytes = 1_000_000,
            MaxTotalBytes = 4_000_000,
            AllowedContentTypes = ["image/png"],
            Fields = [new FormFieldAttachmentPolicy { FieldId = "defect_photo", MaxCount = 1, AllowedContentTypes = ["image/png"] }]
        };

    private static FormSubmissionRequest CreateRepeatAttachmentSubmission(string idempotencyKey, string hashOne, string hashTwo)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            FormVersion = 1,
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = Json("\"Bridge 7\"") },
            Geometry = Json("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["defects"] = ["row-alpha", "row-beta"] },
            Attachments =
            [
                CreateRepeatDescriptor(("att-alpha", "row-alpha"), ("file0", "alpha.png"), (_pngRowOne.Length, hashOne)),
                CreateRepeatDescriptor(("att-beta", "row-beta"), ("file1", "beta.png"), (_pngRowTwo.Length, hashTwo))
            ]
        };

    private static FormSubmissionAttachmentDescriptor CreateRepeatDescriptor(
        (string ClientId, string RowId) identity,
        (string PartName, string FileName) part,
        (long SizeBytes, string Sha256) digest)
        => new()
        {
            ClientAttachmentId = identity.ClientId,
            FieldId = "defect_photo",
            RepeatFieldId = "defects",
            RepeatRowId = identity.RowId,
            PartName = part.PartName,
            Filename = part.FileName,
            ContentType = "image/png",
            SizeBytes = digest.SizeBytes,
            Sha256 = digest.Sha256
        };

    private static DefaultHttpContext CreateRepeatMultipartContext(FormSubmissionRequest submission, IServiceProvider services)
        => CreateMultipartContext(
            submission,
            services,
            CreateRepeatPngFile("file0", "alpha.png", _pngRowOne),
            CreateRepeatPngFile("file1", "beta.png", _pngRowTwo));

    private static FormFile CreateRepeatPngFile(string partName, string fileName, byte[] bytes)
        => new(new MemoryStream(bytes), 0, bytes.Length, partName, fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        };

    private static async Task<FormSubmissionResponse> ExecuteAndReadResponseAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        return ReadResponseBody(context);
    }
}
